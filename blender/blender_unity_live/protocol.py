"""Pure Python, bounded wire framing and validation for Blender Unity Live."""
import json
import math
import base64
import struct
import sys
import zlib
from array import array

PROTOCOL = 1
MAX_FRAME = 64 * 1024 * 1024
MAX_OBJECTS = 100000
MAX_PREVIEW_WIDTH = 1920
MAX_PREVIEW_HEIGHT = 1080


def _little_endian_bytes(values, typecode):
    dtype = getattr(values, "dtype", None)
    expected = "<f4" if typecode == "f" else "<u4"
    if dtype is not None and dtype.str == expected and values.flags.c_contiguous:
        return memoryview(values).cast("B")
    buf = array(typecode, values)
    if sys.byteorder != "little":
        buf.byteswap()
    return buf


def encode_mesh(mesh):
    """Little-endian packed float/index arrays, compressed without a zlib header."""
    fields = ("vertices", "normals", "uv")
    compressor = zlib.compressobj(level=1, wbits=-zlib.MAX_WBITS)
    pieces = [compressor.compress(struct.pack("<4I", *(len(mesh[key]) for key in fields),
                                              len(mesh["submeshes"])))]
    for key in fields:
        pieces.append(compressor.compress(_little_endian_bytes(mesh[key], "f")))
    for submesh in mesh["submeshes"]:
        triangles = _little_endian_bytes(submesh["triangles"], "I")
        count = len(submesh["triangles"])
        pieces.append(compressor.compress(struct.pack("<I", count)))
        pieces.append(compressor.compress(triangles))
    pieces.append(compressor.flush())
    return base64.b64encode(b"".join(pieces)).decode("ascii")


def decode_mesh(encoded):
    """Exact inverse of encode_mesh / ProgressiveMesh.Encode."""
    if not isinstance(encoded, str) or not encoded or len(encoded) > MAX_FRAME:
        raise ValueError("Charge de maillage binaire invalide")
    raw = base64.b64decode(encoded, validate=True)
    decoder = zlib.decompressobj(-zlib.MAX_WBITS)
    data = decoder.decompress(raw, 64 * 1024 * 1024 + 1)
    if len(data) > 64 * 1024 * 1024 or not decoder.eof or decoder.unused_data or len(data) < 16:
        raise ValueError("Maillage binaire invalide ou trop volumineux")
    v_len, n_len, u_len, sub_count = struct.unpack_from("<4I", data, 0)
    if (v_len > 6_000_000 or n_len > 6_000_000 or u_len > 6_000_000 or sub_count > 256
            or v_len % 3 != 0 or n_len not in (0, v_len) or u_len not in (0, v_len // 3 * 2)):
        raise ValueError("En-tête de maillage binaire invalide")
    offset = 16
    def take_floats(count):
        nonlocal offset
        end = offset + count * 4
        if end > len(data):
            raise ValueError("Maillage binaire tronqué")
        arr = array("f")
        arr.frombytes(data[offset:end])
        if sys.byteorder != "little":
            arr.byteswap()
        offset = end
        return list(arr)
    vertices = take_floats(v_len)
    normals = take_floats(n_len)
    uv = take_floats(u_len)
    submeshes = []
    for _ in range(sub_count):
        if offset + 4 > len(data):
            raise ValueError("Sous-maillage binaire tronqué")
        (t_len,) = struct.unpack_from("<I", data, offset)
        offset += 4
        if t_len % 3 != 0 or offset + t_len * 4 > len(data):
            raise ValueError("Triangles binaires invalides")
        arr = array("I")
        arr.frombytes(data[offset:offset + t_len * 4])
        if sys.byteorder != "little":
            arr.byteswap()
        offset += t_len * 4
        submeshes.append({"triangles": list(arr)})
    if offset != len(data):
        raise ValueError("Données de maillage binaire excédentaires")
    return {"vertices": vertices, "normals": normals, "uv": uv, "submeshes": submeshes}


def encode(message):
    payload = json.dumps(message, separators=(",", ":"), allow_nan=False,
                         ensure_ascii=False).encode("utf-8")
    if len(payload) > MAX_FRAME:
        raise ValueError("Scène trop volumineuse (limite : 64 Mio par message)")
    return payload + b"\n"


class Frames:
    def __init__(self):
        self.buffer = bytearray()
        self.preview_header = None
        self.preview_frame = None
        self.preview_filled = 0

    @property
    def preview_pending(self):
        return self.preview_header is not None

    def feed(self, chunk):
        """Raw preview pixels are copied once, straight into their own frame buffer."""
        messages = []
        view = memoryview(chunk)
        pos, size = 0, len(chunk)
        while pos < size:
            if self.preview_header is not None:
                take = min(size - pos, len(self.preview_frame) - self.preview_filled)
                self.preview_frame[self.preview_filled:self.preview_filled + take] = view[pos:pos + take]
                self.preview_filled += take
                pos += take
                if self.preview_filled == len(self.preview_frame):
                    self.preview_header["frame"] = self.preview_frame
                    messages.append(self.preview_header)
                    self.preview_header = self.preview_frame = None
                continue
            end = chunk.find(b"\n", pos)
            if len(self.buffer) + (size if end < 0 else end) - pos > MAX_FRAME:
                raise ValueError("Message trop volumineux")
            if end < 0:
                self.buffer += view[pos:]
                break
            if self.buffer:
                self.buffer += view[pos:end]
                raw = bytes(self.buffer)
                self.buffer = bytearray()
            else:
                raw = chunk[pos:end]
            pos = end + 1
            if not raw:
                continue
            message = json.loads(raw, parse_constant=_invalid_number)
            validate(message)
            if message["type"] == "preview" and message.get("previewFormat") == "rgba":
                # The JSON header is followed by exactly width × height × 4 bytes.
                self.preview_header = message
                self.preview_frame = bytearray(message["previewWidth"] * message["previewHeight"] * 4)
                self.preview_filled = 0
            else:
                messages.append(message)
        return messages


def _invalid_number(value):
    raise ValueError("Nombre JSON invalide : " + value)


def preview_size(message):
    width = message.get("previewWidth")
    height = message.get("previewHeight")
    if (type(width) is not int or type(height) is not int or not 256 <= width <= MAX_PREVIEW_WIDTH
            or not 128 <= height <= MAX_PREVIEW_HEIGHT):
        raise ValueError("Dimensions de l’image Unity invalides")
    return width, height


def _numbers(values, count=None, multiple=None):
    if not isinstance(values, list):
        raise ValueError("Tableau numérique attendu")
    if count is not None and len(values) != count:
        raise ValueError("Taille de vecteur invalide")
    if multiple and len(values) % multiple:
        raise ValueError("Taille de tableau invalide")
    if any(isinstance(v, bool) or not isinstance(v, (int, float)) or
           not math.isfinite(v) or abs(v) > 1e30 for v in values):
        raise ValueError("Nombre non fini ou hors limites")


def validate(message):
    if not isinstance(message, dict) or message.get("protocol") != PROTOCOL:
        raise ValueError("Version de protocole incompatible")
    if message.get("source") != "unity":
        raise ValueError("Source distante invalide")
    if not isinstance(message.get("session"), str) or not message["session"] or len(message["session"]) > 128:
        raise ValueError("Session distante invalide")
    kind = message.get("type")
    for key in ("sequence", "received"):
        if key in message and (type(message[key]) is not int or not 0 <= message[key] <= 2147483647):
            raise ValueError("Numéro de synchronisation invalide")
    if kind == "hello":
        return
    if kind == "preview":
        for key in ("stamp", "unityWait", "unityRender", "unityReadback"):
            value = message.get(key, 0)
            if isinstance(value, bool) or not isinstance(value, (int, float)) or not 0 <= value < 1e15:
                raise ValueError("Mesure de latence invalide")
        if message.get("previewFormat") == "rgba" and "frame" not in message:
            preview_size(message)
            return
        if message.get("previewFormat") != "rgba" and isinstance(message.get("frame"), str):
            return
    if kind == "preview_status" and isinstance(message.get("status"), str):
        return
    if kind == "ack":
        if not message.get("received"):
            raise ValueError("Accusé de réception invalide")
        return
    if kind == "notice":
        if not isinstance(message.get("status"), str):
            raise ValueError("État de liaison invalide")
        return
    if kind != "sync":
        raise ValueError("Message inconnu")
    if "full" in message and type(message["full"]) is not bool:
        raise ValueError("Indicateur de scène complète invalide")
    phase = message.get("phase")
    if phase is not None and phase not in {"layout", "geometry", "complete"}:
        raise ValueError("Phase de synchronisation invalide")
    if "meshTotal" in message and (type(message["meshTotal"]) is not int or message["meshTotal"] < 0):
        raise ValueError("Nombre de maillages invalide")
    objects = message.get("objects", [])
    deleted = message.get("deleted", [])
    if not isinstance(objects, list) or len(objects) > MAX_OBJECTS:
        raise ValueError("Liste d'objets invalide")
    if not isinstance(deleted, list) or len(deleted) > MAX_OBJECTS:
        raise ValueError("Liste de suppressions invalide")
    seen = set()
    for obj in objects:
        if not isinstance(obj, dict):
            raise ValueError("Objet invalide")
        ident = obj.get("id")
        if not isinstance(ident, str) or not ident or len(ident) > 128 or ident in seen:
            raise ValueError("Identifiant absent ou dupliqué")
        seen.add(ident)
        if not isinstance(obj.get("name"), str) or len(obj["name"]) > 1024:
            raise ValueError("Nom invalide")
        if obj.get("kind") not in {"MESH", "EMPTY", "CAMERA", "LIGHT"}:
            raise ValueError("Type d'objet inconnu")
        fields = obj.get("fields")
        if fields is not None and (not isinstance(fields, list) or len(fields) > 11 or any(
                not isinstance(field, str) or field not in
                {"name", "kind", "parentId", "position", "rotation", "scale", "visible", "light", "camera", "mesh", "materials"}
                for field in fields)):
            raise ValueError("Champs de modification invalides")
        if not isinstance(obj.get("parentId", ""), str) or len(obj.get("parentId", "")) > 128:
            raise ValueError("Parent invalide")
        if "visible" in obj and type(obj["visible"]) is not bool:
            raise ValueError("Visibilité invalide")
        _numbers(obj.get("position"), 3)
        _numbers(obj.get("rotation"), 4)
        _numbers(obj.get("scale"), 3)
        if sum(v * v for v in obj["rotation"]) < 1e-12:
            raise ValueError("Quaternion nul")
        mesh_data = obj.get("meshData")
        if mesh_data is not None:
            if obj.get("mesh") is not None:
                raise ValueError("Deux charges de maillage présentes")
            obj["mesh"] = decode_mesh(mesh_data)
            del obj["meshData"]
        mesh_ref = obj.get("meshRef")
        if mesh_ref is not None and (not isinstance(mesh_ref, str) or len(mesh_ref) > 128):
            raise ValueError("Référence de maillage invalide")
        mesh = obj.get("mesh")
        if mesh is not None:
            if not isinstance(mesh, dict):
                raise ValueError("Maillage invalide")
            _numbers(mesh.get("vertices"), multiple=3)
            count = len(mesh["vertices"]) // 3
            normals = mesh.get("normals", [])
            uv = mesh.get("uv", [])
            _numbers(normals, multiple=3)
            _numbers(uv, multiple=2)
            if len(normals) not in (0, count * 3) or len(uv) not in (0, count * 2):
                raise ValueError("Normales ou UV incompatibles")
            submeshes = mesh.get("submeshes", [])
            if not isinstance(submeshes, list):
                raise ValueError("Sous-maillages invalides")
            for submesh in submeshes:
                triangles = submesh.get("triangles") if isinstance(submesh, dict) else None
                if not isinstance(triangles, list) or len(triangles) % 3:
                    raise ValueError("Triangles invalides")
                if any(type(v) is not int or v < 0 or v >= count for v in triangles):
                    raise ValueError("Indice de triangle hors limites")
        materials = obj.get("materials")
        if materials is not None:
            if not isinstance(materials, list) or len(materials) > 4096:
                raise ValueError("Matériaux invalides")
            for material in materials:
                if not isinstance(material, dict):
                    raise ValueError("Matériau invalide")
                _numbers(material.get("color"), 4)
                _numbers([material.get("metallic", 0), material.get("roughness", .5)], 2)
        light = obj.get("light")
        if light is not None:
            if not isinstance(light, dict) or light.get("type") not in {"POINT", "SPOT", "SUN", "AREA"}:
                raise ValueError("Lumière invalide")
            _numbers(light.get("color"), 3)
            _numbers([light.get("energy", 100), light.get("range", 10), light.get("spotAngle", 45)], 3)
        camera = obj.get("camera")
        if camera is not None:
            if not isinstance(camera, dict):
                raise ValueError("Caméra invalide")
            _numbers([camera.get("fov", 50), camera.get("orthoSize", 5),
                      camera.get("near", .1), camera.get("far", 1000)], 4)
    for ident in deleted:
        if not isinstance(ident, str) or not ident or len(ident) > 128:
            raise ValueError("Identifiant supprimé invalide")
    # Reject cycles before any mutation, including self-parenting.
    parents = {obj["id"]: obj.get("parentId", "") for obj in objects}
    finished = set()
    for ident in parents:
        path = set()
        while ident in parents and ident not in finished:
            if ident in path:
                raise ValueError("Hiérarchie cyclique")
            path.add(ident)
            ident = parents[ident]
        finished.update(path)
