"""Bidirectional local Blender 5 / Unity 6 scene link."""
bl_info = {
    "name": "Blender Unity Live",
    "author": "Blender Unity Live",
    "version": (0, 1, 6),
    "blender": (5, 0, 0),
    "location": "Vue 3D > Barre latérale > Unity Live",
    "description": "Synchronisation locale bidirectionnelle avec Unity 6",
    "category": "Import-Export",
}

import errno
import hashlib
import json
import math
import select
import socket
import time
import uuid
from array import array

import bpy
import numpy as np
from bpy.app.handlers import persistent
from bpy.props import BoolProperty, EnumProperty, IntProperty, PointerProperty, StringProperty
from mathutils import Matrix, Quaternion

from .protocol import Frames, MAX_FRAME, MAX_PREVIEW_HEIGHT, MAX_PREVIEW_WIDTH, encode, encode_mesh
from .preview import (
    OVERLAY_HEADER_HEIGHT,
    OVERLAY_MARGIN,
    OVERLAY_MIN_WIDTH,
    cleanup_stream_image,
    configure_preview_area,
    find_preview_area,
    is_preview_area,
    preview,
    tag_preview_areas,
)

ID_KEY = "_bul_id"
SCENE_ID_KEY = "_bul_scene_id"
COLLECTION_ID_KEY = "_bul_collection_id"
_bridge = None
_paused = False
_keymaps = []
_transform_fields = {"position", "rotation", "scale"}
_NAV_MODAL_PREFIXES = (
    "VIEW3D_OT_",
    "SCREEN_OT_",
    "WM_OT_",
    "OUTLINER_OT_",
    "ED_OT_",
    "BUL_OT_",
)
MAX_PREVIEW_TRANSFORMS = 128
PREVIEW_SYNC_WINDOW = 12
RECV_CHUNK = 1024 * 1024
RECV_BUDGET = 4 * 1024 * 1024
# A raw preview frame in progress may exceed the regular budget so it is never split across UI ticks.
RECV_PREVIEW_BUDGET = RECV_BUDGET + MAX_PREVIEW_WIDTH * MAX_PREVIEW_HEIGHT * 4
SOCKET_BUFFER = 8 * 1024 * 1024


def _stamp():
    """Blender-side clock echoed by Unity in preview headers to measure end-to-end latency."""
    return round(time.perf_counter() * 1000.0, 3)


class SyncConflict(ValueError):
    pass


class PayloadTooLargeError(ValueError):
    pass


def _overlap(a, b):
    if a == set() or b == set():
        return False
    if a is None or b is None or "kind" in a or "kind" in b:
        return True
    return bool(a & b or ("parentId" in a and b & _transform_fields)
                or ("parentId" in b and a & _transform_fields))


_dirty_objects = set()
_dirty_data = set()
_all_geometry_dirty = True
_applying = False


def _has_scene_modal_operator():
    wm = getattr(bpy.context, "window_manager", None)
    if wm is None:
        return False
    for window in wm.windows:
        for op in getattr(window, "modal_operators", ()):
            ident = getattr(op, "bl_idname", "")
            if ident and not ident.startswith(_NAV_MODAL_PREFIXES):
                return True
    return False


def _uid(obj, seen):
    ident = obj.get(ID_KEY)
    original_ident = ident
    try:
        ident = uuid.UUID(ident).hex if isinstance(ident, str) else None
    except (ValueError, AttributeError):
        ident = None
    if not ident or ident in seen:
        ident = uuid.uuid4().hex
    if ident != original_ident:
        try:
            obj[ID_KEY] = ident
        except (TypeError, RuntimeError):
            # Linked-library objects cannot hold a local persistent identifier.
            return None
    seen.add(ident)
    return ident


def _datablock_identity(block, key, pool):
    stored = block.get(key)
    if isinstance(stored, str):
        try:
            ident = uuid.UUID(stored).hex
        except ValueError:
            pass
        else:
            first = next((other for other in pool if other.get(key) == stored), block)
            if first == block:
                return ident
    if block.library is not None:
        return uuid.uuid5(uuid.NAMESPACE_URL, bpy.path.abspath(block.library.filepath) + "#" + block.name).hex
    return uuid.uuid4().hex


def _collection_in_scene(scene, target):
    if scene is None or target is None:
        return False
    if target == scene.collection:
        return True
    stack = list(scene.collection.children)
    seen = set()
    while stack:
        col = stack.pop()
        uid = col.session_uid
        if uid in seen:
            continue
        seen.add(uid)
        if col == target:
            return True
        stack.extend(col.children)
    return False


def _collection_subtree(root_col):
    result = set()
    if root_col is None:
        return result
    stack = [root_col]
    while stack:
        col = stack.pop()
        if col in result:
            continue
        result.add(col)
        stack.extend(col.children)
    return result


def _poll_sync_collection(_self, collection):
    return _collection_in_scene(getattr(bpy.context, "scene", None), collection)


def _active_sync_collection(scene):
    if scene is None:
        return None
    col = scene.bul_settings.sync_collection
    if col is not None and col != scene.collection and _collection_in_scene(scene, col):
        return col
    return None


def _kind(obj):
    if obj.type in {"MESH", "CURVE", "SURFACE", "FONT", "META"}:
        return "MESH"
    return obj.type if obj.type in {"CAMERA", "LIGHT"} else "EMPTY"


def _unit(scene):
    return max(1e-9, float(scene.unit_settings.scale_length))


def _finite(value, default=0.0):
    value = float(value)
    return value if math.isfinite(value) else default


def _rounded(values):
    return [round(_finite(v), 6) for v in values]


def _mesh_signature(mesh):
    """Hash numeric buffers directly instead of making a second huge JSON copy."""
    digest = hashlib.blake2b(digest_size=16)
    for field in ("vertices", "normals", "uv"):
        values = mesh[field]
        digest.update(len(values).to_bytes(8, "little"))
        raw = memoryview(values).cast("B") if isinstance(values, np.ndarray) and values.flags.c_contiguous else array("f", values).tobytes()
        digest.update(raw)
    for submesh in mesh["submeshes"]:
        values = submesh["triangles"]
        digest.update(len(values).to_bytes(8, "little"))
        raw = memoryview(values).cast("B") if isinstance(values, np.ndarray) and values.flags.c_contiguous else array("I", values).tobytes()
        digest.update(raw)
    return digest.digest()


def _mesh_to_json(mesh):
    return {
        "vertices": mesh["vertices"].tolist() if isinstance(mesh["vertices"], np.ndarray) else mesh["vertices"],
        "normals": mesh["normals"].tolist() if isinstance(mesh["normals"], np.ndarray) else mesh["normals"],
        "uv": mesh["uv"].tolist() if isinstance(mesh["uv"], np.ndarray) else mesh["uv"],
        "submeshes": [
            {"triangles": s["triangles"].tolist() if isinstance(s["triangles"], np.ndarray) else s["triangles"]}
            for s in mesh["submeshes"]
        ],
    }


def _shared_mesh_key(obj, unit):
    """Only source meshes with no object-dependent evaluation may share a cache."""
    if obj.type == "MESH" and obj.mode == "OBJECT" and not obj.modifiers and not obj.data.shape_keys:
        return obj.data.as_pointer(), unit, len(obj.material_slots)
    return None


def _controlled_transform(obj):
    if obj.parent and obj.parent_type != "OBJECT":
        return True
    if any(not constraint.mute and constraint.influence > 0 for constraint in obj.constraints):
        return True
    animation = obj.animation_data
    return bool(animation and any(driver.data_path.startswith(
        ("location", "rotation_", "scale", "delta_", "matrix_")) for driver in animation.drivers))


def _same_transform(record, current):
    if record.get("parentId", "") != current["parentId"]:
        return False
    for field in ("position", "scale"):
        if any(abs(a - b) > 2e-5 for a, b in zip(record[field], current[field])):
            return False
    # Quaternions q and -q are identical rotations; normalize the received q.
    remote = record["rotation"]
    length = math.sqrt(sum(value * value for value in remote))
    if length < 1e-12:
        return False
    remote = [value / length for value in remote]
    local = current["rotation"]
    return min(max(abs(a - b) for a, b in zip(remote, local)),
               max(abs(a + b) for a, b in zip(remote, local))) <= 2e-5


def _material_record(material):
    color = list(material.diffuse_color) if material else [.8, .8, .8, 1]
    metallic = material.metallic if material else 0
    roughness = material.roughness if material else .5
    if material and material.use_nodes and material.node_tree:
        node = next((n for n in material.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
        if node:
            color = list(node.inputs["Base Color"].default_value)
            metallic = node.inputs["Metallic"].default_value
            roughness = node.inputs["Roughness"].default_value
    return {"name": (material.get("bul_source_name") or material.name) if material else "Material",
            "color": _rounded(color), "metallic": round(_finite(metallic), 6),
            "roughness": round(_finite(roughness, .5), 6)}


def _mesh_record(obj, depsgraph, unit):
    evaluated = obj.evaluated_get(depsgraph)
    mesh = evaluated.to_mesh(preserve_all_data_layers=True, depsgraph=depsgraph)
    empty_f = np.empty(0, dtype="<f4")
    if mesh is None:
        return {"vertices": empty_f, "normals": empty_f, "uv": empty_f, "submeshes": []}
    try:
        mesh.calc_loop_triangles()
        loop_count = len(mesh.loops)
        tri_count = len(mesh.loop_triangles)
        slot_count = max(1, len(mesh.materials), len(obj.material_slots))
        if loop_count == 0 or tri_count == 0:
            empty_u = np.empty(0, dtype="<u4")
            return {"vertices": empty_f, "normals": empty_f, "uv": empty_f,
                    "submeshes": [{"triangles": empty_u} for _ in range(slot_count)]}

        # Bulk foreach_get + C-level unique avoids per-corner Python dictionary overhead.
        positions = np.empty((len(mesh.vertices), 3), dtype="<f4")
        vertex_indices = np.empty(loop_count, dtype="<u4")
        corner_normals = np.empty((loop_count, 3), dtype="<f4")
        mesh.vertices.foreach_get("co", positions.ravel())
        mesh.loops.foreach_get("vertex_index", vertex_indices)
        mesh.corner_normals.foreach_get("vector", corner_normals.ravel())

        layer = mesh.uv_layers.active
        if layer:
            texcoords = np.empty((loop_count, 2), dtype="<f4")
            layer.data.foreach_get("uv", texcoords.ravel())
        else:
            texcoords = np.zeros((loop_count, 2), dtype="<f4")

        n_clean = np.round(np.nan_to_num(corner_normals[:, (0, 2, 1)], nan=0.0, posinf=0.0, neginf=0.0), 5)
        n_clean += 0.0
        uv_clean = np.round(np.nan_to_num(texcoords, nan=0.0, posinf=0.0, neginf=0.0), 5)
        uv_clean += 0.0

        packed = np.empty((loop_count, 6), dtype=np.int32)
        packed[:, 0] = vertex_indices.view(np.int32)
        packed[:, 1:4] = n_clean.view(np.int32)
        packed[:, 4:6] = uv_clean.view(np.int32)
        _, first_idx, inverse = np.unique(
            packed.view(np.dtype((np.void, 24))).ravel(),
            return_index=True,
            return_inverse=True,
        )

        unique_pos = positions[vertex_indices[first_idx]] * unit
        pos_clean = np.nan_to_num(unique_pos[:, (0, 2, 1)], nan=0.0, posinf=0.0, neginf=0.0)
        vertices = np.ascontiguousarray(np.round(pos_clean, 6), dtype="<f4").ravel()
        vertices += 0.0
        normals = np.ascontiguousarray(n_clean[first_idx], dtype="<f4").ravel()
        uv = np.ascontiguousarray(uv_clean[first_idx], dtype="<f4").ravel()

        tri_loops = np.empty((tri_count, 3), dtype="<u4")
        mesh.loop_triangles.foreach_get("loops", tri_loops.ravel())
        remap = inverse.astype("<u4", copy=False)
        remapped_tris = np.ascontiguousarray(remap[tri_loops[:, (0, 2, 1)]], dtype="<u4")

        if slot_count == 1:
            submeshes = [{"triangles": remapped_tris.ravel()}]
        else:
            mat_indices = np.empty(tri_count, dtype=np.int32)
            mesh.loop_triangles.foreach_get("material_index", mat_indices)
            clamped = np.clip(mat_indices, 0, slot_count - 1)
            order = np.argsort(clamped, kind="stable")
            sorted_tris = np.ascontiguousarray(remapped_tris[order], dtype="<u4").ravel()
            counts = np.bincount(clamped, minlength=slot_count)
            ends = np.cumsum(counts) * 3
            starts = np.empty(slot_count, dtype=np.int64)
            starts[0] = 0
            starts[1:] = ends[:-1]
            submeshes = [{"triangles": sorted_tris[s:e]} for s, e in zip(starts, ends)]

        return {"vertices": vertices, "normals": normals, "uv": uv, "submeshes": submeshes}
    finally:
        evaluated.to_mesh_clear()


def _object_transform(obj, parent, depsgraph, unit):
    matrix = obj.evaluated_get(depsgraph).matrix_world.copy()
    if parent is not None:
        matrix = parent.evaluated_get(depsgraph).matrix_world.inverted_safe() @ matrix
    position, rotation, scale = matrix.decompose()
    # q and -q represent the same orientation; normalize sign for stable deltas.
    if rotation.w < 0:
        rotation.negate()
    return {"position": _rounded((position.x * unit, position.z * unit, position.y * unit)),
            "rotation": _rounded((-rotation.x, -rotation.z, -rotation.y, rotation.w)),
            "scale": _rounded((scale.x, scale.z, scale.y))}


def _is_hidden(obj):
    try:
        return bool(obj.hide_render or obj.hide_get())
    except RuntimeError:
        return True


def _metadata(obj, ident, ids, depsgraph, unit, material_cache=None):
    parent_id = ids.get(obj.parent, "")
    result = {"id": ident, "name": obj.name, "kind": _kind(obj), "parentId": parent_id,
              **_object_transform(obj, obj.parent if parent_id else None, depsgraph, unit),
              "visible": not _is_hidden(obj)}
    if result["kind"] == "MESH":
        def record(material):
            if material_cache is None:
                return _material_record(material)
            key = material.as_pointer() if material else 0
            if key not in material_cache:
                material_cache[key] = _material_record(material)
            return material_cache[key]
        result["materials"] = ([record(slot.material) for slot in obj.material_slots]
                               or [record(None)])
    elif result["kind"] == "LIGHT":
        light = obj.data
        result["light"] = {"type": light.type, "color": _rounded(light.color),
                           "energy": round(_finite(light.energy), 6),
                           "range": round(_finite(light.cutoff_distance * unit), 6),
                           "spotAngle": round(_finite(math.degrees(light.spot_size), 45), 6) if light.type == "SPOT" else 45}
    elif result["kind"] == "CAMERA":
        camera = obj.data
        # Render aspect and sensor fit affect the actual vertical camera angle.
        frame = camera.view_frame(scene=bpy.context.scene)
        vertical = max((abs(corner.y / corner.z) for corner in frame if abs(corner.z) > 1e-9), default=0) if camera.type != "ORTHO" else 0
        result["camera"] = {"orthographic": camera.type == "ORTHO",
                            "fov": round(_finite(math.degrees(2 * math.atan(vertical)), 50), 6) if vertical else 50,
                            "orthoSize": round(_finite(max((abs(corner.y) for corner in frame), default=5) * unit, 5), 6),
                            "near": round(_finite(camera.clip_start * unit, .1), 6),
                            "far": round(_finite(camera.clip_end * unit, 1000), 6)}
    return result


class Bridge:
    def __init__(self, scene):
        self.scene_uid = scene.session_uid
        col = _active_sync_collection(scene)
        self.sync_collection_uid = col.session_uid if col is not None else None
        self.base_scene_id = _datablock_identity(scene, SCENE_ID_KEY, bpy.data.scenes)
        self.collection_id = _datablock_identity(col, COLLECTION_ID_KEY, bpy.data.collections) if col is not None else None
        self.scene_id = uuid.uuid5(uuid.UUID(self.base_scene_id), self.collection_id).hex if self.collection_id else self.base_scene_id
        self.session = uuid.uuid4().hex
        self.peer_session = None
        self.peer_name = ""
        self.progressive = False
        self.binary_mesh = False
        self.awaiting_unity_init = False
        self.awaiting_unity_add = False
        self.excluded_ids = set()
        self.stream = None
        self.stream_end = 0
        self.incoming_stream = None
        self.preview_request = None
        self.preview_camera_supported = False
        self.last_preview_camera = None
        self.next_preview_camera = 0
        self.viewport_fingerprints = {}
        self.active_viewport_ptr = 0
        self.blocked = False
        self.sequence = 0
        self.remote_revision = 0
        self.ack_due = False
        self.pending = {}
        self.pending_fields = {}
        self.unsent = []
        self.sock = None
        self.connecting = False
        self.ready = False
        self.frames = Frames()
        self.outgoing = bytearray()
        self.next_connect = 0
        self.connect_started = 0
        self.last_tick = 0
        self.next_geometry = 0
        self.geometry_collection_uid = None
        self.baseline = {}
        self.geometry = {}
        self.materials = {}
        self.transform_updates = {}
        self.live_baseline = {}
        self.next_transform = 0
        self.full = True
        self.port = scene.bul_settings.port
        self.last_unit = _unit(scene)
        self.ui_dirty = True
        self.next_redraw = 0
        self.preview_dirty = False
        self.latest_preview = None
        self.incoming_stream = None
        self.modal_active = False
        self.change_stamp = None

    @property
    def scene(self):
        for scene in bpy.data.scenes:
            if scene.session_uid == self.scene_uid:
                return scene
        return None

    def _sync_collection(self):
        if self.sync_collection_uid is None:
            return None
        scene = self.scene
        if scene is None:
            return None
        col = scene.bul_settings.sync_collection
        if col is not None and col.session_uid == self.sync_collection_uid and _collection_in_scene(scene, col):
            return col
        return None

    def status(self, text):
        scene = self.scene
        if scene is not None:
            if scene.bul_settings.status != text:
                scene.bul_settings.status = text
                self.ui_dirty = True

    def close(self, reason="Arrêté", retry_delay=2):
        if self.sock:
            try:
                self.sock.close()
            except OSError:
                pass
        self.sock = None
        self.ready = False
        self.blocked = False
        self.awaiting_unity_init = False
        self.awaiting_unity_add = False
        self.preview_request = None
        self.binary_mesh = False
        self.preview_camera_supported = False
        self.last_preview_camera = None
        self.next_preview_camera = 0
        self.viewport_fingerprints.clear()
        self.active_viewport_ptr = 0
        self.latest_preview = None
        self.incoming_stream = None
        self.transform_updates.clear()
        self.live_baseline.clear()
        self.modal_active = False
        if preview.scene_uid == self.scene_uid:
            preview.clear()
        self.connecting = False
        self.outgoing.clear()
        self.frames = Frames()
        self.next_connect = time.monotonic() + retry_delay
        _dirty_objects.clear()
        _dirty_data.clear()
        self.status(reason)

    def queue(self, message):
        try:
            payload = encode(message)
        except ValueError as error:
            raise PayloadTooLargeError(str(error)) from error
        if len(self.outgoing) + len(payload) > MAX_FRAME + 1:
            raise ValueError("Envoi saturé : réduire la scène ou la fréquence")
        self.outgoing.extend(payload)

    def envelope(self, kind):
        return {"protocol": 1, "type": kind, "source": "blender", "session": self.session}

    def acknowledge(self, revision):
        if not 0 <= revision <= self.sequence:
            raise ValueError("Accusé de réception Blender invalide")
        for seq in list(self.pending):
            if seq <= revision:
                del self.pending[seq]
                del self.pending_fields[seq]
        if self.stream_end and revision >= self.stream_end:
            self.stream_end = 0
        if not self.pending and not self.full and self.stream is None:
            self.status("Synchronisé · " + self.peer_name)

    def queue_sync(self, message):
        seq = self.sequence + 1
        stamp = self.change_stamp if self.change_stamp is not None else _stamp()
        try:
            payload = encode(dict(message, sequence=seq, stamp=stamp))
        except ValueError as error:
            raise PayloadTooLargeError(str(error)) from error
        if len(self.pending) >= 16 or sum(map(len, self.pending.values())) + len(payload) > MAX_FRAME * 2:
            raise ValueError("Trop de changements en attente")
        self.change_stamp = None
        self.sequence = seq
        self.pending[seq] = payload
        fields = {obj["id"]: (set(obj["fields"]) if "fields" in obj else None) for obj in message["objects"]}
        fields.update((ident, None) for ident in message["deleted"])
        self.pending_fields[seq] = fields
        self.unsent.append(seq)
        self.status("Synchronisation · " + self.peer_name)

    def accept_hello(self, message):
        self.peer_name = str(message.get("sceneName", "Unity"))[:128]
        if message.get("status") or message.get("live") != 1:
            self.blocked = True
            self.status(str(message.get("status") or "Mettre à jour le package Unity.")[:155])
            return
        resume = message.get("resume") is True
        initial_source = message.get("initialSource")
        unity_init = (not resume) and initial_source in {"unity", "unity_add"}
        unity_add = unity_init and initial_source == "unity_add"
        self.progressive = message.get("progressive") == 1
        self.binary_mesh = message.get("binaryMesh") == 1
        self.preview_camera_supported = message.get("previewCamera") == 1
        if resume:
            if message["session"] != self.peer_session:
                self.peer_session = None
                raise ValueError("La session Unity a changé pendant la reprise")
            self.awaiting_unity_init = False
            self.awaiting_unity_add = False
            self.acknowledge(message.get("received", 0))
        else:
            self.sequence = self.remote_revision = 0
            self.ack_due = False
            self.full = not unity_init
            self.awaiting_unity_init = unity_init
            self.awaiting_unity_add = unity_add
            self.excluded_ids.clear()
            self.stream = None
            self.stream_end = 0
            self.incoming_stream = None
            self.pending.clear()
            self.pending_fields.clear()
            self.baseline.clear()
            self.live_baseline.clear()
            self.geometry.clear()
            self.materials.clear()
        self.unsent = list(self.pending)
        self.peer_session = message["session"]
        scene = self.scene
        if scene is not None and scene.library is None and scene.get(SCENE_ID_KEY) != self.base_scene_id:
            scene[SCENE_ID_KEY] = self.base_scene_id
        col = self._sync_collection()
        if col is not None and col.library is None and self.collection_id and col.get(COLLECTION_ID_KEY) != self.collection_id:
            col[COLLECTION_ID_KEY] = self.collection_id
        self.ready = True
        prefix = "Reprise · " if resume else ("Ajout depuis Unity · " if unity_add else ("Réception depuis Unity · " if unity_init else "Import initial · "))
        self.status(prefix + self.peer_name)

    def connect(self):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.setblocking(False)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, SOCKET_BUFFER)
        code = self.sock.connect_ex(("127.0.0.1", self.port))
        accepted = {0, errno.EINPROGRESS, errno.EWOULDBLOCK, errno.EALREADY, 10035, 10036, 10037}
        if code not in accepted:
            self.close("En attente de Unity…")
            return
        self.connecting = True
        self.connect_started = time.monotonic()
        self.status("Connexion à Unity…")

    def network(self):
        if not self.sock:
            if time.monotonic() >= self.next_connect:
                self.connect()
            return
        if self.connecting:
            _, writable, exceptional = select.select([], [self.sock], [self.sock], 0)
            if exceptional or time.monotonic() - self.connect_started > 5:
                self.close("En attente de Unity…")
                return
            if not writable:
                return
            if self.sock.getsockopt(socket.SOL_SOCKET, socket.SO_ERROR):
                self.close("En attente de Unity…")
                return
            self.connecting = False
            scene = self.scene
            if scene is None:
                self.close("Scène introuvable")
                return
            col = self._sync_collection()
            scene_name = f"{scene.name} · {col.name}" if col is not None else scene.name
            hello = self.envelope("hello")
            hello.update(live=1, progressive=1, binaryMesh=1, unityInit=1, sceneId=self.scene_id, sceneName=scene_name,
                         resume=self.peer_session is not None, received=self.remote_revision)
            if self.peer_session is not None:
                hello["resumeSession"] = self.peer_session
            self.queue(hello)
        elif not self.ready and not self.blocked and time.monotonic() - self.connect_started > 10:
            self.close("Unity ne répond pas au protocole")
            return
        # Bound work per UI tick; never block Blender's main thread on I/O.
        received = 0
        while received < RECV_BUDGET or (self.frames.preview_pending and received < RECV_PREVIEW_BUDGET):
            try:
                data = self.sock.recv(RECV_CHUNK)
            except BlockingIOError:
                break
            if not data:
                raise ConnectionError("Unity déconnecté")
            received += len(data)
            for message in self.frames.feed(data):
                if message["type"] == "hello":
                    self.accept_hello(message)
                elif self.ready:
                    if message["session"] != self.peer_session:
                        raise ValueError("Session Unity incompatible")
                    if message["type"] in {"preview", "preview_status"}:
                        self.latest_preview = message
                        continue
                    if message["type"] == "ack":
                        self.acknowledge(message["received"])
                        continue
                    if message["type"] == "notice":
                        self.blocked = True
                        self.ready = False
                        self.status(message["status"][:155])
                        continue
                    seq = message.get("sequence", 0)
                    if not 0 < seq <= self.remote_revision + 1:
                        raise ValueError("Séquence Unity interrompue")
                    if seq > self.remote_revision:
                        try:
                            self.apply(message)
                        except SyncConflict as conflict:
                            # Do not acknowledge or overwrite either editor's changes.
                            self.status(str(conflict)[:155])
                            self.blocked = True
                            self.ready = False
                            try:
                                self.queue(dict(self.envelope("notice"), status=str(conflict)[:250]))
                            except ValueError:
                                pass
                            continue
                        self.remote_revision = seq
                    self.ack_due = True

    def flush(self):
        if not self.sock or self.connecting:
            return
        for _ in range(16):
            if not self.outgoing and self.ready:
                if self.ack_due:
                    self.queue(dict(self.envelope("ack"), received=self.remote_revision))
                    self.ack_due = False
                else:
                    while self.unsent and not self.outgoing:
                        payload = self.pending.get(self.unsent.pop(0))
                        if payload is not None:
                            self.outgoing.extend(payload)
                    if not self.outgoing:
                        self.request_preview()
            if not self.outgoing:
                break
            try:
                count = self.sock.send(memoryview(self.outgoing)[:262144])
            except BlockingIOError:
                break
            if count == 0:
                raise ConnectionError("Connexion fermée")
            del self.outgoing[:count]

    def display_preview(self, scene):
        message, self.latest_preview = self.latest_preview, None
        if message is None or not self.ready or not scene.bul_settings.unity_preview:
            return
        previous_status = preview.status
        if message["type"] == "preview":
            try:
                preview.receive(scene, message)
            except (ValueError, TypeError) as error:
                preview.status = str(error)
        else:
            preview.status = message["status"][:155]
        if preview.status != previous_status:
            self.ui_dirty = True
        self.preview_dirty = True

    def request_preview(self):
        if not self.progressive:
            return
        settings = self.scene.bul_settings
        value = (settings.unity_preview, settings.preview_width, settings.preview_fps, settings.preview_quality)
        if value == self.preview_request:
            return
        self.preview_request = value
        self.queue(dict(
            self.envelope("preview_request"),
            previewEnabled=value[0],
            previewWidth=value[1],
            previewFps=value[2],
            previewQuality=value[3],
            previewFormat="rgba",
        ))
        if value[0]:
            preview.subscribe(self.scene)
        else:
            preview.clear()

    def objects(self):
        seen, result = set(), {}
        scene = self.scene
        col = self._sync_collection()
        source = (obj for obj in col.all_objects if scene.objects.get(obj.name) == obj) if col is not None else scene.objects
        for obj in source:
            if obj.library or obj.is_library_indirect:
                continue
            if self.excluded_ids and obj.get(ID_KEY) in self.excluded_ids:
                continue
            ident = _uid(obj, seen)
            if ident:
                result[obj] = ident
        return result

    def collect(self, force=False, suppress_ids=None, suppress_fields=None, geometry_allowed=True):
        global _all_geometry_dirty
        ids = self.objects()
        # Flush the editable BMesh before acquiring evaluated objects. Acquiring
        # the graph first can leave to_mesh() one edit behind indefinitely.
        editing = set()
        for obj in ids:
            if obj.mode == "EDIT" and obj.type == "MESH":
                editing.add(obj)
                if geometry_allowed or force or ids[obj] not in self.baseline:
                    obj.update_from_editmode()
        if editing and (geometry_allowed or force or any(ids[obj] not in self.baseline for obj in editing)):
            bpy.context.view_layer.update()
        depsgraph = bpy.context.evaluated_depsgraph_get()
        unit = _unit(self.scene)
        if unit != self.last_unit:
            force = True
            self.last_unit = unit
        changed, current = [], {}
        next_geometry = self.geometry.copy()
        next_materials = {}
        shared_evaluated, material_cache = {}, {}
        collection = self.scene.bul_settings.geometry_collection
        scoped_objects = set(collection.all_objects) if collection else None
        dirty_shared_data = {obj.data.as_pointer() for obj in ids
                             if obj.as_pointer() in _dirty_objects and _shared_mesh_key(obj, unit)}
        suppress_ids = suppress_ids or set()
        suppress_fields = suppress_fields or {}
        for obj, ident in ids.items():
            metadata = _metadata(obj, ident, ids, depsgraph, unit, material_cache)
            previous = self.baseline.get(ident)
            material_signature = metadata.get("materials")
            current[ident] = metadata
            suppressed = suppress_fields.get(ident, set())
            dirty = force or ident not in self.baseline or _all_geometry_dirty
            if obj.as_pointer() in _dirty_objects or (obj.data and obj.data.as_pointer() in _dirty_data):
                dirty = True
            if obj.data and obj.data.as_pointer() in dirty_shared_data:
                dirty = True
            if obj in editing:
                dirty = True
            mesh = None
            mesh_changed = False
            new_mesh = previous is None or previous["kind"] != "MESH"
            scoped = scoped_objects is None or obj in scoped_objects
            if metadata["kind"] == "MESH" and (dirty or new_mesh) and (force or new_mesh or (geometry_allowed and scoped)):
                shared_key = _shared_mesh_key(obj, unit)
                cached = shared_evaluated.get(shared_key) if shared_key else None
                if cached:
                    mesh, mesh_signature = cached
                else:
                    mesh = _mesh_record(obj, depsgraph, unit)
                    mesh_signature = _mesh_signature(mesh)
                    if shared_key:
                        shared_evaluated[shared_key] = mesh, mesh_signature
                mesh_changed = self.geometry.get(ident) != mesh_signature
                next_geometry[ident] = mesh_signature
            # Ignore only fields actually supplied by the peer. A pending local
            # mesh/material edit on the same UUID must survive a transform delta.
            # Also compare against live_baseline so cancelling a modal transform
            # still reverts Unity even if the final pose matches self.baseline.
            live_prev = self.live_baseline.get(ident)
            changed_fields = {
                key for key, value in metadata.items()
                if key != "id" and key not in suppressed and (
                    value != (previous or {}).get(key)
                    or (live_prev is not None and key in live_prev and value != live_prev[key])
                )}
            send_mesh = mesh is not None and "mesh" not in suppressed and (
                force or mesh_changed or previous is None)
            if force or changed_fields or send_mesh:
                record = metadata.copy()
                if send_mesh:
                    if self.binary_mesh:
                        record["meshData"] = encode_mesh(mesh)
                    else:
                        record["mesh"] = _mesh_to_json(mesh)
                    changed_fields.add("mesh")
                if "materials" in record and ("materials" in suppressed or (
                        not force and self.materials.get(ident) == material_signature)):
                    del record["materials"]
                if not force and previous is not None:
                    record["fields"] = sorted(changed_fields)
                if ident not in suppress_ids:
                    changed.append(record)
            if material_signature is not None:
                # Keep a separate payload baseline so transform deltas preserve
                # existing material node graphs on the opposite endpoint.
                next_materials[ident] = material_signature
        deleted = [ident for ident in self.baseline if ident not in current and ident not in suppress_ids]
        self.baseline = current
        self.geometry = {ident: value for ident, value in next_geometry.items() if ident in current}
        self.materials = next_materials
        if geometry_allowed:
            _dirty_objects.clear()
            _dirty_data.clear()
            _all_geometry_dirty = False
        return changed, deleted

    def sync(self):
        global _all_geometry_dirty
        limit = PREVIEW_SYNC_WINDOW if self.scene.bul_settings.unity_preview else 15
        if not self.ready or self.awaiting_unity_init or self.outgoing or self.unsent or len(self.pending) >= limit:
            return
        if self.progressive and (self.full or self.stream is not None or self.stream_end):
            if not self.pending:
                if self.full:
                    self.start_stream()
                elif self.stream is not None:
                    self.stream_geometry()
            return
        previous = self.baseline, self.geometry, self.materials
        now = time.monotonic()
        collection = self.scene.bul_settings.geometry_collection
        collection_uid = collection.session_uid if collection is not None else None
        if collection_uid != self.geometry_collection_uid:
            self.geometry_collection_uid = collection_uid
            _all_geometry_dirty = True
            self.next_geometry = 0
        geometry_allowed = self.full or now >= self.next_geometry
        changed, deleted = self.collect(force=self.full, geometry_allowed=geometry_allowed)
        self.transform_updates.clear()
        self.live_baseline.clear()
        modal = _has_scene_modal_operator()
        if changed or deleted or self.full or (self.modal_active and not modal):
            message = self.envelope("sync")
            message.update(full=self.full, objects=changed, deleted=deleted, modal=modal)
            try:
                self.queue_sync(message)
            except Exception:
                # A failed serialization/queue must never consume local edits.
                self.baseline, self.geometry, self.materials = previous
                _all_geometry_dirty = True
                raise
            self.modal_active = modal
            self.ui_dirty = True
            self.full = False
        elif geometry_allowed:
            # Nothing reached Unity: do not charge this wait to a later, unrelated edit.
            self.change_stamp = None
        if geometry_allowed:
            finished = time.monotonic()
            elapsed = finished - now
            if self.scene.bul_settings.unity_preview:
                self.next_geometry = finished + max(0.03, min(0.25, elapsed * 2.0))
            else:
                self.next_geometry = finished + max(0.08, min(0.5, elapsed * 4.0))

    def sync_preview_transforms(self, scene, now):
        if (not self.transform_updates or not self.ready or self.full
                or self.awaiting_unity_init or self.stream is not None or self.stream_end
                or self.outgoing or _unit(scene) != self.last_unit):
            return False
        updates, self.transform_updates = self.transform_updates, {}
        graph = bpy.context.evaluated_depsgraph_get()
        changed = []
        for ident, name in updates.items():
            obj = scene.objects.get(name)
            previous = self.baseline.get(ident)
            if obj is None or obj.get(ID_KEY) != ident or previous is None or _kind(obj) != previous["kind"]:
                continue
            parent = obj.parent
            parent_ident = ""
            if parent is not None and not parent.library and scene.objects.get(parent.name) == parent:
                candidate_ident = parent.get(ID_KEY)
                if isinstance(candidate_ident, str) and candidate_ident in self.baseline:
                    parent_ident = candidate_ident
                else:
                    parent = None
            else:
                parent = None
            if parent_ident != previous["parentId"]:
                continue
            transform = _object_transform(obj, parent, graph, self.last_unit)
            last_sent = self.live_baseline.get(ident) or previous
            if (transform["position"] == last_sent["position"]
                    and transform["rotation"] == last_sent["rotation"]
                    and transform["scale"] == last_sent["scale"]):
                continue
            self.live_baseline[ident] = transform
            changed.append(dict(transform, id=ident))
        if changed:
            modal = _has_scene_modal_operator()
            stamp = self.change_stamp if self.change_stamp is not None else _stamp()
            self.change_stamp = None
            self.queue(dict(self.envelope("live_transform"), objects=changed, modal=modal, stamp=stamp))
            self.modal_active = modal
            return True
        self.change_stamp = None
        return False

    def _active_view_3d(self, scene):
        wm = getattr(bpy.context, "window_manager", None)
        if wm is None:
            return None
        candidates = []
        changed_ptr = 0
        for window in wm.windows:
            if window.scene != scene or window.screen is None:
                continue
            for area in window.screen.areas:
                if area.type != "VIEW_3D":
                    continue
                space = area.spaces.active
                rv3d = getattr(space, "region_3d", None) if space is not None else None
                if rv3d is None:
                    continue
                ptr = area.as_pointer()
                fp = (
                    tuple(round(float(v), 5) for v in rv3d.view_location),
                    round(float(rv3d.view_distance), 5),
                    tuple(round(float(v), 6) for v in rv3d.view_rotation),
                    rv3d.view_perspective,
                    round(float(rv3d.window_matrix[1][1]), 5),
                )
                if self.viewport_fingerprints.get(ptr) != fp:
                    changed_ptr = ptr
                self.viewport_fingerprints[ptr] = fp
                candidates.append((ptr, area.width * area.height, rv3d))
        if not candidates:
            self.viewport_fingerprints.clear()
            self.active_viewport_ptr = 0
            return None
        valid_ptrs = {ptr for ptr, _, _ in candidates}
        for ptr in list(self.viewport_fingerprints):
            if ptr not in valid_ptrs:
                del self.viewport_fingerprints[ptr]
        if changed_ptr:
            self.active_viewport_ptr = changed_ptr
        elif self.active_viewport_ptr not in valid_ptrs:
            self.active_viewport_ptr = max(candidates, key=lambda item: item[1])[0]
        return next(rv3d for ptr, _, rv3d in candidates if ptr == self.active_viewport_ptr)

    def sync_preview_camera(self, scene, now):
        settings = scene.bul_settings
        if not settings.unity_preview or not settings.sync_viewport_camera:
            self.last_preview_camera = None
            return
        if not self.ready or not self.preview_camera_supported or self.outgoing or now < self.next_preview_camera:
            return
        rv3d = self._active_view_3d(scene)
        if rv3d is None:
            return
        try:
            view_inv = rv3d.view_matrix.inverted()
        except ValueError:
            return
        unit = _unit(scene)
        pos_b = view_inv.translation
        rot_b = view_inv.to_quaternion()
        pos_u = (round(float(pos_b.x) * unit, 5), round(float(pos_b.z) * unit, 5), round(float(pos_b.y) * unit, 5))
        rot_u = (round(-float(rot_b.x), 6), round(-float(rot_b.z), 6), round(-float(rot_b.y), 6), round(float(rot_b.w), 6))
        is_ortho = not rv3d.is_perspective
        distance = round(max(0.01, float(rv3d.view_distance) * unit), 5)
        m11 = abs(float(rv3d.window_matrix[1][1]))
        if is_ortho:
            fov = 60.0
            ortho_size = round(max(0.01, (1.0 / max(1e-5, m11)) * unit), 5)
        else:
            fov = round(max(5.0, min(170.0, math.degrees(2.0 * math.atan(1.0 / max(1e-5, m11))))), 3)
            ortho_size = round(max(0.01, distance * 0.5), 5)
        state = (pos_u, rot_u, distance, fov, ortho_size, is_ortho)
        if state == self.last_preview_camera:
            return
        self.last_preview_camera = state
        self.next_preview_camera = now + 1 / max(5, settings.preview_fps)
        self.queue(dict(
            self.envelope("preview_camera"),
            stamp=_stamp(),
            viewPosition=list(pos_u),
            viewRotation=list(rot_u),
            viewDistance=distance,
            viewFov=fov,
            viewOrthoSize=ortho_size,
            viewOrthographic=is_ortho,
        ))

    def start_stream(self):
        global _all_geometry_dirty
        ids = self.objects()
        graph = bpy.context.evaluated_depsgraph_get()
        unit = _unit(self.scene)
        material_cache = {}
        metadata = {ident: _metadata(obj, ident, ids, graph, unit, material_cache)
                    for obj, ident in ids.items()}
        meshes = [(ident, obj) for obj, ident in ids.items() if metadata[ident]["kind"] == "MESH"]
        layout = [{k: v for k, v in record.items() if k != "materials"} for record in metadata.values()]
        message = dict(self.envelope("sync"), phase="layout", full=True,
                       objects=layout, deleted=[], meshTotal=len(meshes))
        self.queue_sync(message)
        self.baseline = metadata
        self.materials = {ident: metadata[ident]["materials"] for ident, _ in meshes}
        self.last_unit = unit
        self.geometry.clear()
        self.stream = {"meshes": meshes, "cursor": 0, "unit": unit,
                       "known": set(), "shared": {}, "carry": None,
                       "palettes": {}, "known_palettes": set()}
        self.full = False
        _dirty_objects.clear()
        _dirty_data.clear()
        _all_geometry_dirty = False
        self.status("Hiérarchie · " + self.peer_name)

    def stream_geometry(self):
        stream = self.stream
        meshes = stream["meshes"]
        if stream["cursor"] == len(meshes) and stream["carry"] is None:
            self.queue_sync(dict(self.envelope("sync"), phase="complete", full=False, objects=[], deleted=[]))
            self.stream_end = self.sequence
            self.stream = None
            return

        start = time.monotonic()
        remaining_bytes = 2 * 1024 * 1024
        remaining_raw = 24 * 1024 * 1024
        batch = []
        graph = None
        while len(batch) < 384 and (not batch or time.monotonic() - start < .010):
            if stream["carry"] is not None:
                record, raw = stream["carry"]
                stream["carry"] = None
            elif stream["cursor"] == len(meshes):
                break
            else:
                ident, obj = meshes[stream["cursor"]]
                stream["cursor"] += 1
                try:
                    if obj.get(ID_KEY) != ident or _kind(obj) != "MESH":
                        self.restart_stream()
                        return
                    shared_key = _shared_mesh_key(obj, stream["unit"])
                    sig = stream["shared"].get(shared_key) if shared_key else None
                    mesh = None
                    if sig is None:
                        if obj.mode == "EDIT" and obj.type == "MESH":
                            obj.update_from_editmode()
                            bpy.context.view_layer.update()
                            graph = None
                        if graph is None:
                            graph = bpy.context.evaluated_depsgraph_get()
                        mesh = _mesh_record(obj, graph, stream["unit"])
                        sig = _mesh_signature(mesh)
                        if shared_key:
                            stream["shared"][shared_key] = sig
                except ReferenceError:
                    self.restart_stream()
                    return
                palette = self.materials[ident]
                palette_key = tuple(id(material) for material in palette)
                palette_ref = stream["palettes"].get(palette_key)
                if palette_ref is None:
                    palette_ref = hashlib.blake2b(json.dumps(palette, sort_keys=True, separators=(",", ":"))
                                                  .encode("utf-8"), digest_size=16).hexdigest()
                    stream["palettes"][palette_key] = palette_ref
                record = {"id": ident, "meshRef": sig.hex(), "materialRef": palette_ref}
                if palette_ref not in stream["known_palettes"]:
                    record["materials"] = palette
                    stream["known_palettes"].add(palette_ref)
                raw = 0
                if sig not in stream["known"]:
                    raw = 4 * (sum(len(mesh[key]) for key in ("vertices", "normals", "uv"))
                               + sum(len(submesh["triangles"]) for submesh in mesh["submeshes"]))
                    record["meshData"] = encode_mesh(mesh)
                    stream["known"].add(sig)
                self.geometry[ident] = sig
            size = len(record.get("meshData", "")) + 200 + 400 * len(record.get("materials", []))
            if batch and (size > remaining_bytes or raw > remaining_raw):
                stream["carry"] = record, raw
                break
            batch.append(record)
            remaining_bytes -= size
            remaining_raw -= raw
        if batch:
            try:
                self.queue_sync(dict(self.envelope("sync"), phase="geometry", full=False, objects=batch, deleted=[]))
            except PayloadTooLargeError as error:
                self.blocked = True
                self.ready = False
                self.stream = None
                self.status(str(error)[:155])
                try:
                    self.queue(dict(self.envelope("notice"), status=str(error)[:250]))
                except ValueError:
                    pass
                return
        self.status(f'Maillages {stream["cursor"]}/{len(meshes)} · {self.peer_name}')

    def restart_stream(self):
        self.stream = None
        self.full = True
        self.status("Scène modifiée pendant l’import · reprise de l’envoi")

    def apply(self, message):
        global _applying, _all_geometry_dirty
        initial_unity = self.awaiting_unity_init
        initial_add = initial_unity and self.awaiting_unity_add
        phase = message.get("phase")
        if phase == "geometry":
            if not initial_unity or self.incoming_stream is None:
                raise ValueError("Lot de géométrie Unity inattendu")
            ids = self.objects()
            by_id = {ident: obj for obj, ident in ids.items()}
            unit = _unit(self.scene)
            stream = self.incoming_stream
            _applying = True
            try:
                for record in message.get("objects", []):
                    ident = record["id"]
                    obj = by_id.get(ident)
                    if obj is None:
                        continue
                    _ensure_object_mode(obj)
                    _apply_payload(obj, record, unit, shared_meshes=stream["shared_meshes"])
                    _dirty_objects.add(obj.as_pointer())
                    fields = stream["changed_fields"].setdefault(ident, set())
                    fields.update(key for key, value in record.items() if value is not None)
                    stream["count"] += 1
            finally:
                _applying = False
            total = stream["total"]
            self.status(f"Réception · {stream['count']}/{total} · {self.peer_name}")
            self.ui_dirty = True
            return
        if phase == "complete":
            if not initial_unity or self.incoming_stream is None:
                raise ValueError("Fin d'import Unity inattendue")
            stream = self.incoming_stream
            self.incoming_stream = None
            ids = self.objects()
            by_id = {ident: obj for obj, ident in ids.items()}
            if stream["initial_add"]:
                self.excluded_ids = set(by_id) - stream["incoming_ids"]
            else:
                self.excluded_ids.clear()
            self.collect(suppress_ids=stream["delete_ids"], suppress_fields=stream["changed_fields"])
            self.awaiting_unity_init = False
            self.awaiting_unity_add = False
            self.status("Synchronisé · " + self.peer_name)
            self.ui_dirty = True
            return
        if initial_unity and not initial_add and not message.get("full"):
            raise ValueError("Attente de la scène initiale Unity")
        if initial_add and message.get("full"):
            raise ValueError("Envoi d'ajout Unity invalide")
        if self.full:
            raise ValueError("Attente de l’envoi initial Blender")
        ids = self.objects()
        by_id = {ident: obj for obj, ident in ids.items()}
        originals = message.get("objects", [])
        changed_fields = {record["id"]: set(record.get("fields") or [key for key, value in record.items() if value is not None])
                          for record in originals}
        depsgraph = bpy.context.evaluated_depsgraph_get()
        unit = _unit(self.scene)
        transform_only = (not initial_unity and not message.get("full") and not message.get("deleted")
                          and unit == self.last_unit
                          and all(ident in by_id and ident in self.baseline and fields and fields <= _transform_fields
                                  and (by_id[ident].parent is None or by_id[ident].parent in ids)
                                  for ident, fields in changed_fields.items()))
        records = []
        for original in originals:
            if phase == "layout":
                self.incoming_stream = {
                    "shared_meshes": {},
                    "incoming_ids": incoming_ids,
                    "delete_ids": delete_ids,
                    "changed_fields": changed_fields,
                    "initial_add": initial_add,
                    "total": message.get("meshTotal", 0),
                    "count": 0,
                }
                self.status(f"Réception · 0/{self.incoming_stream['total']} · {self.peer_name}")
                self.ui_dirty = True
                return
            if initial_unity:
                records.append(original)
                continue
            ident = original["id"]
            mask = set(original["fields"]) if "fields" in original else None
            obj = by_id.get(ident)
            if any(ident in fields and _overlap(mask, fields[ident]) for fields in self.pending_fields.values()):
                raise SyncConflict("Modifications en conflit : " + original["name"])
            if not obj:
                if ident in self.baseline:
                    raise SyncConflict("Conflit sur l’objet supprimé dans Blender : " + original["name"])
                records.append(original)
                continue
            previous = self.baseline.get(ident)
            if transform_only:
                parent_id = ids.get(obj.parent, "")
                local = {"id": ident, "kind": _kind(obj), "parentId": parent_id,
                         **_object_transform(obj, obj.parent if parent_id else None, depsgraph, unit)}
            else:
                local = _metadata(obj, ident, ids, depsgraph, unit)
            changed = {key for key, value in local.items() if key != "id" and
                       (previous is None or previous.get(key) != value)}
            if original.get("mesh") is not None and _kind(obj) == "MESH":
                if self.geometry.get(ident) != _mesh_signature(_mesh_record(obj, depsgraph, unit)):
                    changed.add("mesh")
            if _overlap(mask, changed):
                raise SyncConflict("Modifications en conflit : " + obj.name)
            if mask is None:
                records.append(original)
                continue
            # The packet includes a complete object for protocol validation, but
            # only the named fields may replace a local edit.
            merged = {key: value for key, value in local.items()
                      if key not in {"mesh", "materials", "camera", "light"}}
            merged.update((key, original[key]) for key in mask if key in original)
            records.append(merged)
        incoming_ids = {record["id"] for record in records}
        delete_ids = set(message.get("deleted", []))
        if not initial_unity:
            for ident in delete_ids:
                obj = by_id.get(ident)
                if obj and (any(ident in fields for fields in self.pending_fields.values()) or
                            _metadata(obj, ident, ids, depsgraph, unit) != self.baseline.get(ident) or
                            (_kind(obj) == "MESH" and self.geometry.get(ident) != _mesh_signature(_mesh_record(obj, depsgraph, unit)))):
                    raise SyncConflict("Conflit avec la suppression de : " + obj.name)
        if message.get("full"):
            delete_ids.update(set(by_id) - incoming_ids)
        if not transform_only:
            # Validate relationships against unchanged existing ancestors as well.
            parents = {ident: (obj.parent.get(ID_KEY, "") if obj.parent in ids else "") for ident, obj in by_id.items()}
            parents.update({record["id"]: record.get("parentId", "") for record in records})
            finished = set()
            for start in incoming_ids:
                path, ident = set(), start
                while ident in parents and ident not in finished:
                    if ident in path:
                        raise ValueError("Hiérarchie cyclique reçue")
                    path.add(ident)
                    ident = parents[ident]
                finished.update(path)
        # Preflight the complete batch before deleting or modifying anything.
        # Blender object datablocks can belong to more than one scene, and
        # replacing/removing one would otherwise affect an unrelated scene.
        for ident in incoming_ids | delete_ids:
            obj = by_id.get(ident)
            if not obj:
                continue
            _ensure_object_mode(obj)
            if len(obj.users_scene) > 1:
                raise ValueError("Objet partagé entre plusieurs scènes : " + obj.name +
                                 ". Créer une copie propre à cette scène avant la synchronisation.")
        preserve_transform = {ident for ident, mask in changed_fields.items()
                              if ident in by_id and not mask & (_transform_fields | {"parentId", "kind"})}
        for record in records:
            obj = by_id.get(record["id"])
            if not obj or not _controlled_transform(obj):
                continue
            converting = obj.type != record["kind"] and not (
                _kind(obj) == record["kind"] and
                (record["kind"] == "EMPTY" or (record["kind"] == "MESH" and record.get("mesh") is None)))
            current = _metadata(obj, record["id"], ids, depsgraph, unit)
            if converting or not _same_transform(record, current):
                raise ValueError("Transformation pilotée par contrainte, driver ou parentage spécial : " +
                                 obj.name + ". Modifier cet objet dans Blender.")
            preserve_transform.add(record["id"])
        target_col = self._sync_collection()
        subtree = _collection_subtree(target_col) if target_col is not None else None
        _applying = True
        try:
            for ident in delete_ids:
                obj = by_id.pop(ident, None)
                if obj:
                    if subtree is not None and any(col not in subtree for col in obj.users_collection):
                        for col in list(obj.users_collection):
                            if col in subtree:
                                col.objects.unlink(obj)
                    else:
                        old_data = obj.data
                        bpy.data.objects.remove(obj, do_unlink=True)
                        _cleanup_orphaned_data(old_data)
            if not transform_only:
                for record in records:
                    ident = record["id"]
                    previous_obj = by_id.get(ident)
                    obj = _ensure_object(self.scene, previous_obj, record, target_col)
                    by_id[ident] = obj
                    obj.name = record["name"]
                    obj[ID_KEY] = ident
                    _apply_payload(obj, record, unit)
                    if obj is not previous_obj or record.get("mesh") is not None:
                        _dirty_objects.add(obj.as_pointer())
                    if previous_obj is None and record["kind"] == "MESH" and record.get("mesh") is None:
                        changed_fields.setdefault(ident, set()).add("mesh")
            identity = Matrix.Identity(4)
            for record in records:
                obj = by_id[record["id"]]
                if record["id"] not in preserve_transform:
                    parent = by_id.get(record.get("parentId"))
                    if not transform_only:
                        obj.parent = parent if parent != obj else None
                    if obj.matrix_parent_inverse != identity:
                        obj.matrix_parent_inverse = identity
                    p, q, s = record["position"], record["rotation"], record["scale"]
                    rotation = Quaternion((q[3], -q[0], -q[2], -q[1]))
                    rotation.normalize()
                    obj.rotation_mode = "QUATERNION"
                    obj.location = (p[0] / unit, p[2] / unit, p[1] / unit)
                    obj.rotation_quaternion = rotation
                    obj.scale = (s[0], s[2], s[1])
                if not transform_only:
                    visible = record.get("visible", True)
                    try:
                        obj.hide_set(not visible)
                    except RuntimeError:
                        pass
                    obj.hide_render = not visible
            bpy.context.view_layer.update()
            if transform_only:
                graph = bpy.context.evaluated_depsgraph_get()
                for record in records:
                    ident = record["id"]
                    current = _object_transform(by_id[ident], by_id.get(record.get("parentId")), graph, unit)
                    self.baseline[ident].update((field, current[field]) for field in changed_fields[ident])
                return
            if phase == "layout":
                self.incoming_stream = {
                    "shared_meshes": {},
                    "incoming_ids": incoming_ids,
                    "delete_ids": delete_ids,
                    "changed_fields": changed_fields,
                    "initial_add": initial_add,
                    "total": message.get("meshTotal", 0),
                    "count": 0,
                }
                self.status(f"Réception · 0/{self.incoming_stream['total']} · {self.peer_name}")
                self.ui_dirty = True
                return
            if initial_unity:
                if initial_add:
                    self.excluded_ids = set(by_id) - incoming_ids
                else:
                    self.excluded_ids.clear()
                self.collect(suppress_ids=delete_ids, suppress_fields=changed_fields)
                self.awaiting_unity_init = False
                self.awaiting_unity_add = False
                self.status("Synchronisé · " + self.peer_name)
                self.ui_dirty = True
                return
            # Geometry updates caused by changed dependencies are recorded by the depsgraph handler.
            previous = self.baseline, self.geometry, self.materials
            changed, deleted = self.collect(suppress_ids=delete_ids, suppress_fields=changed_fields)
            if changed or deleted:
                response = self.envelope("sync")
                response.update(full=False, objects=changed, deleted=deleted)
                try:
                    self.queue_sync(response)
                except Exception:
                    self.baseline, self.geometry, self.materials = previous
                    _all_geometry_dirty = True
                    raise
            self.ui_dirty = True
        finally:
            _applying = False


def _cleanup_orphaned_data(data):
    if data is None or data.users != 0:
        return
    materials = list(getattr(data, "materials", ()))
    if isinstance(data, bpy.types.Mesh):
        bpy.data.meshes.remove(data)
    elif isinstance(data, bpy.types.Light):
        bpy.data.lights.remove(data)
    elif isinstance(data, bpy.types.Camera):
        bpy.data.cameras.remove(data)
    for mat in materials:
        if mat and mat.users == 0 and mat.name.startswith("BUL_"):
            bpy.data.materials.remove(mat)


def _ensure_object(scene, obj, record, target_collection=None):
    kind = record["kind"]
    if obj and obj.type == kind:
        return obj
    if obj and _kind(obj) == kind and (kind == "EMPTY" or (kind == "MESH" and record.get("mesh") is None)):
        # A transform-only delta must preserve native curves, text and rigs.
        return obj
    if kind == "MESH":
        data = bpy.data.meshes.new(record["name"] + "_LiveMesh")
    elif kind == "LIGHT":
        data = bpy.data.lights.new(record["name"], "POINT")
    elif kind == "CAMERA":
        data = bpy.data.cameras.new(record["name"])
    else:
        data = None
    replacement = bpy.data.objects.new(record["name"], data)
    if obj:
        for collection in obj.users_collection:
            collection.objects.link(replacement)
        replacement.parent = obj.parent
        replacement.matrix_parent_inverse = obj.matrix_parent_inverse.copy()
        replacement.matrix_world = obj.matrix_world.copy()
        for child in list(obj.children):
            world = child.matrix_world.copy()
            child.parent = replacement
            child.matrix_world = world
        old_data = obj.data
        bpy.data.objects.remove(obj, do_unlink=True)
        _cleanup_orphaned_data(old_data)
    else:
        collection = target_collection
        if collection is None:
            collection = bpy.data.collections.get("Blender Unity Live")
            if collection is None:
                collection = bpy.data.collections.new("Blender Unity Live")
                scene.collection.children.link(collection)
            elif collection.name not in scene.collection.children:
                scene.collection.children.link(collection)
        collection.objects.link(replacement)
    return replacement


def _ensure_object_mode(obj):
    if obj is None or obj.mode == "OBJECT":
        return
    if obj.type == "MESH":
        obj.update_from_editmode()
    view_layer = bpy.context.view_layer
    previous_active = view_layer.objects.active
    try:
        view_layer.objects.active = obj
        bpy.ops.object.mode_set(mode="OBJECT")
    except RuntimeError as error:
        raise SyncConflict("Objet en cours d’édition dans Blender : " + obj.name) from error
    finally:
        if previous_active is not None and previous_active != obj:
            try:
                view_layer.objects.active = previous_active
            except ReferenceError:
                pass


def _apply_payload(obj, record, unit, shared_meshes=None):
    payload = record.get("mesh")
    mesh_ref = record.get("meshRef")
    reused_shared = False
    if payload is not None and obj.type == "MESH":
        vertices = payload["vertices"]
        points = [(vertices[i] / unit, vertices[i + 2] / unit, vertices[i + 1] / unit)
                  for i in range(0, len(vertices), 3)]
        faces, slots = [], []
        seen_faces = set()
        for slot, submesh in enumerate(payload.get("submeshes", [])):
            triangles = submesh["triangles"]
            for i in range(0, len(triangles), 3):
                a, b, c = triangles[i], triangles[i + 2], triangles[i + 1]
                if a == b or b == c or a == c:
                    continue
                face_key = tuple(sorted((a, b, c)))
                if face_key in seen_faces:
                    continue
                seen_faces.add(face_key)
                faces.append((a, b, c))
                slots.append(slot)
        mesh = bpy.data.meshes.new(obj.name + "_LiveMesh")
        mesh.from_pydata(points, [], faces)
        mesh.update()
        if slots and len(slots) == len(mesh.polygons):
            mesh.polygons.foreach_set("material_index", slots)
        for polygon in mesh.polygons:
            polygon.use_smooth = True
        uv = payload.get("uv", [])
        if uv:
            layer = mesh.uv_layers.new(name="UVMap")
            for loop in mesh.loops:
                index = loop.vertex_index * 2
                layer.data[loop.index].uv = (uv[index], uv[index + 1])
        normals = payload.get("normals", [])
        if normals and points:
            converted = [(normals[i], normals[i + 2], normals[i + 1]) for i in range(0, len(normals), 3)]
            mesh.normals_split_custom_set_from_vertices(converted)
        old = obj.data
        for material in old.materials:
            mesh.materials.append(material)
        obj.data = mesh
        if shared_meshes is not None and mesh_ref:
            shared_meshes[mesh_ref] = mesh
        # A Unity mesh already includes evaluated deformation/modifiers.
        obj.modifiers.clear()
        if old.users == 0:
            bpy.data.meshes.remove(old)
    elif payload is None and shared_meshes is not None and mesh_ref in shared_meshes and obj.type == "MESH":
        old = obj.data
        obj.data = shared_meshes[mesh_ref]
        obj.modifiers.clear()
        reused_shared = True
        if old.users == 0:
            bpy.data.meshes.remove(old)
    if record.get("materials") is not None and obj.type == "MESH":
        if reused_shared and [_material_record(m) for m in obj.data.materials] == record["materials"]:
            return
        if obj.data.users > 1 or obj.data.library is not None:
            obj.data = obj.data.copy()
        saved_indices = None
        if payload is None and len(obj.data.polygons) > 0:
            saved_indices = np.empty(len(obj.data.polygons), dtype=np.int32)
            obj.data.polygons.foreach_get("material_index", saved_indices)
        old_materials = list(obj.data.materials)
        new_materials = []
        for index, material in enumerate(record["materials"]):
            key = "BUL_" + record["id"] + "_" + str(index)
            mat = bpy.data.materials.get(key) or bpy.data.materials.new(key)
            source_name = material.get("name")
            if source_name:
                mat["bul_source_name"] = str(source_name)
            elif "bul_source_name" in mat:
                del mat["bul_source_name"]
            mat.diffuse_color = tuple(max(0, min(1, v)) for v in material["color"])
            mat.metallic = max(0, min(1, material.get("metallic", 0)))
            mat.roughness = max(0, min(1, material.get("roughness", .5)))
            mat.use_nodes = True
            node = next((n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
            if node:
                node.inputs["Base Color"].default_value = mat.diffuse_color
                node.inputs["Metallic"].default_value = mat.metallic
                node.inputs["Roughness"].default_value = mat.roughness
            new_materials.append(mat)
        for index, mat in enumerate(new_materials):
            if index < len(obj.data.materials):
                obj.data.materials[index] = mat
            else:
                obj.data.materials.append(mat)
        while len(obj.data.materials) > len(new_materials):
            obj.data.materials.pop()
        if saved_indices is not None and len(new_materials) > 0:
            clamped = np.clip(saved_indices, 0, len(new_materials) - 1)
            obj.data.polygons.foreach_set("material_index", clamped)
        for mat in old_materials:
            if mat and mat.users == 0 and mat.name.startswith("BUL_"):
                bpy.data.materials.remove(mat)
    if payload is not None and obj.type == "MESH":
        # Blender clamps material_index while there are no slots, so assign it
        # only after the final material list has been installed.
        if slots and len(slots) == len(obj.data.polygons):
            for polygon, slot in zip(obj.data.polygons, slots):
                polygon.material_index = slot
    light = record.get("light")
    if light and obj.type == "LIGHT":
        if obj.data.library is not None:
            obj.data = obj.data.copy()
        obj.data.type = light["type"]
        obj.data.color = tuple(max(0, min(1, v)) for v in light["color"])
        obj.data.energy = max(0, light.get("energy", 100))
        obj.data.cutoff_distance = max(.001, light.get("range", 10) / unit)
        if obj.data.type == "SPOT":
            obj.data.spot_size = math.radians(max(1, min(179, light.get("spotAngle", 45))))
    camera = record.get("camera")
    if camera and obj.type == "CAMERA":
        if obj.data.library is not None:
            obj.data = obj.data.copy()
        obj.data.type = "ORTHO" if camera.get("orthographic") else "PERSP"
        obj.data.sensor_fit = "VERTICAL"
        obj.data.angle_y = math.radians(max(1, min(179, camera.get("fov", 50))))
        obj.data.ortho_scale = max(.001, camera.get("orthoSize", 5) * 2 / unit)
        obj.data.clip_start = max(.0001, camera.get("near", .1) / unit)
        obj.data.clip_end = max(obj.data.clip_start + .001, camera.get("far", 1000) / unit)


@persistent
def _depsgraph_changed(scene, depsgraph):
    global _all_geometry_dirty
    if not _bridge:
        return
    if _paused or _bridge.blocked or not _bridge.ready:
        _all_geometry_dirty = True
        return
    track_transforms = (_bridge.ready and scene.session_uid == _bridge.scene_uid
                        and scene.bul_settings.unity_preview)
    for update in depsgraph.updates:
        data = update.id
        if isinstance(data, bpy.types.Object):
            if (update.is_updated_geometry or update.is_updated_transform) and _bridge.change_stamp is None:
                _bridge.change_stamp = _stamp()
            if update.is_updated_geometry:
                _dirty_objects.add(data.original.as_pointer())
            if track_transforms and update.is_updated_transform:
                obj = data.original
                ident = obj.get(ID_KEY)
                if isinstance(ident, str) and ident in _bridge.baseline and (ident in _bridge.transform_updates
                        or len(_bridge.transform_updates) < MAX_PREVIEW_TRANSFORMS):
                    _bridge.transform_updates[ident] = obj.name
        elif isinstance(data, (bpy.types.Mesh, bpy.types.Curve, bpy.types.MetaBall)):
            _dirty_data.add(data.original.as_pointer())


@persistent
def _undo_changed(*_args):
    global _all_geometry_dirty
    _all_geometry_dirty = True
    if _bridge is not None and _bridge.stream is not None:
        _bridge.restart_stream()
    cleanup_stream_image()
    preview.restore_after_undo(getattr(bpy.context, "scene", None))


@persistent
def _file_loaded(*_args):
    _stop()
    preview._overlay_layouts.clear()


@persistent
def _save_pre(*_args):
    preview.sync_overlay_to_scene(getattr(bpy.context, "scene", None))
    cleanup_stream_image()


def _timer():
    global _bridge, _all_geometry_dirty
    scene = getattr(bpy.context, "scene", None)
    if _paused or scene is None:
        return .25
    col = _active_sync_collection(scene)
    col_uid = col.session_uid if col is not None else None
    if _bridge and (scene.session_uid != _bridge.scene_uid or col_uid != _bridge.sync_collection_uid):
        reason = "Changement de périmètre…" if scene.session_uid == _bridge.scene_uid else "Arrêté"
        try:
            _bridge.close(reason)
        finally:
            _bridge = None
    if not _bridge:
        _all_geometry_dirty = True
        _bridge = Bridge(scene)
    bridge = _bridge
    try:
        bridge.network()
        now = time.monotonic()
        if bridge.stream is not None or bridge.full:
            bridge.last_tick = now
            bridge.sync()
        elif (scene.bul_settings.unity_preview and bridge.transform_updates
              and not _dirty_objects and not _dirty_data and not _all_geometry_dirty):
            # Send transform deltas right away without scanning the whole scene via collect().
            bridge.sync_preview_transforms(scene, now)
        elif (scene.bul_settings.unity_preview and _has_scene_modal_operator()
              and not _dirty_objects and not _dirty_data and not _all_geometry_dirty):
            # Defer full-scene collect() while a modal transform gesture is active.
            pass
        elif now - bridge.last_tick >= 1 / max(1, scene.bul_settings.rate):
            bridge.last_tick = now
            bridge.sync()
        elif scene.bul_settings.unity_preview:
            bridge.sync_preview_transforms(scene, now)
        bridge.sync_preview_camera(scene, now)
        bridge.flush()
        bridge.display_preview(scene)
    except (OSError, ValueError, RuntimeError, ReferenceError, TypeError, KeyError, OverflowError) as error:
        if isinstance(error, ConnectionError):
            if bridge.ready or bridge.blocked:
                bridge.close("Reconnexion à Unity…", retry_delay=0.25)
            else:
                bridge.close("En attente de Unity…", retry_delay=1.0)
        elif isinstance(error, PayloadTooLargeError):
            bridge.blocked = True
            bridge.ready = False
            bridge.stream = None
            bridge.status(str(error)[:155])
            try:
                bridge.queue(dict(bridge.envelope("notice"), status=str(error)[:250]))
            except ValueError:
                pass
        else:
            print("[Blender Unity Live]", type(error).__name__, error)
            bridge.close("Erreur : " + str(error)[:160])
    now = time.monotonic()
    active_scene = bridge.scene
    if bridge.preview_dirty:
        mode = active_scene.bul_settings.preview_mode if active_scene else "WINDOW"
        tag_preview_areas(getattr(bpy.context, "window_manager", None), mode)
        bridge.preview_dirty = False
    if bridge.ui_dirty and now >= bridge.next_redraw:
        wm = getattr(bpy.context, "window_manager", None)
        for window in wm.windows if wm else []:
            for area in window.screen.areas if window.screen else []:
                if area.type == "VIEW_3D":
                    for region in area.regions:
                        if region.type == "UI":
                            region.tag_redraw()
        bridge.ui_dirty = False
        bridge.next_redraw = now + .25
    return .005 if active_scene and active_scene.bul_settings.unity_preview else .02


def _stop():
    global _bridge
    if _bridge:
        _bridge.close()
        _bridge = None
    _dirty_objects.clear()
    _dirty_data.clear()


def _preview_mode_updated(_self, context):
    wm = getattr(context, "window_manager", None)
    if not wm:
        return
    for window in wm.windows:
        for area in window.screen.areas if window.screen else []:
            if area.type == "VIEW_3D" or is_preview_area(area):
                area.tag_redraw()


class BUL_Settings(bpy.types.PropertyGroup):
    port: IntProperty(name="Port local", default=9876, min=1024, max=65535)
    rate: IntProperty(name="Mises à jour / seconde", default=15, min=1, max=60)
    status: StringProperty(name="État", default="Arrêté")
    sync_collection: PointerProperty(name="Collection synchronisée", type=bpy.types.Collection,
        poll=_poll_sync_collection,
        description="Synchroniser uniquement les objets de cette collection (et ses sous-collections). Vide : toute la scène")
    geometry_collection: PointerProperty(name="Collection modélisée", type=bpy.types.Collection,
        description="Limiter l’envoi des retouches de maillage à cette collection. Vide : toute la scène")
    unity_preview: BoolProperty(name="Aperçu caméra Unity", default=False,
        description="Afficher le rendu de la caméra Unity dans Blender")
    sync_viewport_camera: BoolProperty(name="Suivre la vue 3D Blender", default=False,
        description="Synchroniser la vue Scene Unity avec la Vue 3D Blender en direct (si aucune caméra fixe n’est verrouillée dans Unity)")
    preview_mode: EnumProperty(
        name="Mode d’aperçu",
        items=[
            ("WINDOW", "Vue dockée", "Afficher l’aperçu dans un éditeur Image Editor dockable ou une fenêtre séparée"),
            ("VIEWPORT", "Incrustation Vue 3D", "Afficher l’aperçu en incrustation dans le coin de la Vue 3D"),
        ],
        default="WINDOW",
        update=_preview_mode_updated,
    )
    preview_width: IntProperty(name="Largeur de l’aperçu", min=256, max=1920, default=640)
    preview_fps: IntProperty(name="FPS max", min=5, max=60, default=60)
    preview_quality: IntProperty(name="Qualité JPEG", min=40, max=95, default=82,
        description="Qualité utilisée lorsque le flux est transmis en JPEG")
    preview_overlay_x: IntProperty(name="Position X", default=16, min=0, max=16384)
    preview_overlay_y: IntProperty(name="Position Y", default=24, min=0, max=16384)
    preview_overlay_width: IntProperty(name="Taille d’affichage", default=480, min=120, max=4096)


class BUL_OT_preview_interact(bpy.types.Operator):
    bl_idname = "bul.preview_interact"
    bl_label = "Ajuster l’aperçu Unity"
    bl_options = {"INTERNAL"}

    @classmethod
    def poll(cls, context):
        return (context.area is not None and context.area.type == "VIEW_3D"
                and context.region is not None and context.scene is not None
                and context.scene.bul_settings.unity_preview
                and context.scene.bul_settings.preview_mode == "VIEWPORT")

    def invoke(self, context, event):
        handle = preview.hit_test_overlay(context.scene, context.region, event.mouse_region_x, event.mouse_region_y)
        if handle is None:
            return {"PASS_THROUGH"}
        rect = preview.overlay_rect(context.scene, context.region)
        if rect is None:
            return {"PASS_THROUGH"}
        self.handle = handle
        self.start_rect = rect
        self.start_mouse = (event.mouse_region_x, event.mouse_region_y)
        self.orig_values = preview.get_overlay_layout(context.scene)
        preview.active_handle = handle
        if context.window is not None:
            context.window.cursor_modal_set("HAND" if handle == "MOVE" else "SCROLL_XY")
        context.area.tag_redraw()
        context.window_manager.modal_handler_add(self)
        return {"RUNNING_MODAL"}

    def modal(self, context, event):
        scene = context.scene
        region = context.region
        if scene is None or region is None:
            return self._finish(context, {"CANCELLED"})
        if event.type == "MOUSEMOVE":
            sx, sy, sw, sh = self.start_rect
            dx = event.mouse_region_x - self.start_mouse[0]
            dy = event.mouse_region_y - self.start_mouse[1]
            if self.handle == "MOVE":
                _, _, ow = preview.get_overlay_layout(scene)
                max_x = max(OVERLAY_MARGIN, region.width - sw - OVERLAY_MARGIN)
                max_y = max(OVERLAY_MARGIN, region.height - sh - OVERLAY_HEADER_HEIGHT - OVERLAY_MARGIN)
                preview.set_overlay_layout(
                    scene,
                    max(OVERLAY_MARGIN, min(sx + dx, max_x)),
                    max(OVERLAY_MARGIN, min(sy + dy, max_y)),
                    ow,
                )
            else:
                tex_w, tex_h = preview.size
                aspect = tex_w / max(1, tex_h)
                if self.handle in {"BR", "TR"}:
                    anchor_x = sx
                    cand_w_x = sw + dx
                    max_w_x = region.width - OVERLAY_MARGIN - anchor_x
                else:
                    anchor_x = sx + sw
                    cand_w_x = sw - dx
                    max_w_x = anchor_x - OVERLAY_MARGIN

                if self.handle in {"TL", "TR"}:
                    anchor_y = sy
                    cand_h_y = sh + dy
                    max_h_y = region.height - OVERLAY_MARGIN - OVERLAY_HEADER_HEIGHT - anchor_y
                else:
                    anchor_y = sy + sh + OVERLAY_HEADER_HEIGHT
                    cand_h_y = sh - dy
                    max_h_y = anchor_y - OVERLAY_HEADER_HEIGHT - OVERLAY_MARGIN

                cand_w_y = cand_h_y * aspect
                chosen = cand_w_x if abs(cand_w_x - sw) >= abs(cand_w_y - sw) else cand_w_y
                max_w = max(OVERLAY_MIN_WIDTH, min(max_w_x, max_h_y * aspect))
                new_w = max(OVERLAY_MIN_WIDTH, min(int(round(chosen)), int(round(max_w))))
                new_h = max(1, int(round(new_w / aspect)))
                new_x = anchor_x if self.handle in {"BR", "TR"} else anchor_x - new_w
                new_y = anchor_y if self.handle in {"TL", "TR"} else anchor_y - OVERLAY_HEADER_HEIGHT - new_h
                preview.set_overlay_layout(
                    scene,
                    max(OVERLAY_MARGIN, new_x),
                    max(OVERLAY_MARGIN, new_y),
                    new_w,
                )
            tag_preview_areas(context.window_manager, "VIEWPORT")
            return {"RUNNING_MODAL"}
        if event.type == "LEFTMOUSE" and event.value == "RELEASE":
            return self._finish(context, {"FINISHED"})
        if event.type in {"RIGHTMOUSE", "ESC"} and event.value == "PRESS":
            preview.set_overlay_layout(scene, *self.orig_values)
            return self._finish(context, {"CANCELLED"})
        return {"RUNNING_MODAL"}

    def _finish(self, context, result):
        preview.active_handle = None
        if context.window is not None:
            context.window.cursor_modal_restore()
        tag_preview_areas(context.window_manager, "VIEWPORT")
        return result


class BUL_OT_open_preview_docked(bpy.types.Operator):
    bl_idname = "bul.open_preview_docked"
    bl_label = "Vue dockée"
    bl_description = "Ouvrir l’aperçu Unity dans une zone dockable et redimensionnable"

    def execute(self, context):
        settings = context.scene.bul_settings
        settings.unity_preview = True
        settings.preview_mode = "WINDOW"
        preview.subscribe(context.scene)
        _, existing = find_preview_area(context.window_manager)
        if existing is not None:
            existing.tag_redraw()
            return {"FINISHED"}
        if context.area is None or context.screen is None:
            return {"CANCELLED"}
        before = set(context.screen.areas)
        try:
            result = bpy.ops.screen.area_split(direction="VERTICAL", factor=0.35)
        except RuntimeError as error:
            self.report({"WARNING"}, str(error))
            return {"CANCELLED"}
        if "FINISHED" not in result:
            return {"CANCELLED"}
        created = [area for area in context.screen.areas if area not in before]
        if not created:
            return {"CANCELLED"}
        configure_preview_area(created[0])
        return {"FINISHED"}


class BUL_OT_open_preview_window(bpy.types.Operator):
    bl_idname = "bul.open_preview_window"
    bl_label = "Fenêtre séparée"
    bl_description = "Ouvrir l’aperçu Unity dans une fenêtre Blender détachée"

    def execute(self, context):
        settings = context.scene.bul_settings
        settings.unity_preview = True
        settings.preview_mode = "WINDOW"
        preview.subscribe(context.scene)
        existing_win, existing_area = find_preview_area(context.window_manager)
        if existing_area is not None and existing_win is not None and existing_win != context.window:
            existing_area.tag_redraw()
            return {"FINISHED"}
        before = set(context.window_manager.windows)
        bpy.ops.wm.window_new()
        created = [win for win in context.window_manager.windows if win not in before]
        if not created or created[0].screen is None or not created[0].screen.areas:
            return {"CANCELLED"}
        target = max(created[0].screen.areas, key=lambda area: area.width * area.height)
        configure_preview_area(target)
        return {"FINISHED"}


class BUL_OT_start(bpy.types.Operator):
    bl_idname = "bul.start"
    bl_label = "Reprendre la liaison"

    def execute(self, context):
        global _paused, _bridge
        _paused = False
        if _bridge and _bridge.scene_uid == context.scene.session_uid:
            _bridge.port = context.scene.bul_settings.port
            _bridge.next_connect = 0
        elif _bridge:
            _bridge.close()
            _bridge = None
        if not bpy.app.timers.is_registered(_timer):
            bpy.app.timers.register(_timer, first_interval=.05, persistent=True)
        return {"FINISHED"}


class BUL_OT_stop(bpy.types.Operator):
    bl_idname = "bul.stop"
    bl_label = "Mettre la liaison en pause"

    def execute(self, context):
        global _paused, _bridge
        _paused = True
        if _bridge:
            if _bridge.stream is not None:
                _bridge.restart_stream()
            _bridge.pending.clear()
            _bridge.pending_fields.clear()
            _bridge.unsent.clear()
            _bridge.peer_session = None
            _bridge.close("En pause")
            if _bridge.scene is None:
                _bridge = None
        if context.scene and context.scene.bul_settings.status != "En pause":
            context.scene.bul_settings.status = "En pause"
        return {"FINISHED"}


class BUL_PT_panel(bpy.types.Panel):
    bl_label = "Blender Unity Live"
    bl_idname = "BUL_PT_panel"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Unity Live"

    def draw(self, context):
        layout = self.layout
        settings = context.scene.bul_settings
        layout.label(text="En pause" if _paused else settings.status, icon="LINKED" if _bridge and _bridge.ready else "UNLINKED")
        column = layout.column()
        column.enabled = _paused
        column.prop(settings, "port")
        layout.prop(settings, "rate")
        layout.prop(settings, "sync_collection")
        layout.prop(settings, "geometry_collection")
        layout.prop(settings, "unity_preview")
        if settings.unity_preview:
            layout.prop(settings, "preview_mode", text="Mode")
            layout.prop(settings, "sync_viewport_camera")
            layout.prop(settings, "preview_width")
            row = layout.row(align=True)
            row.prop(settings, "preview_fps")
            row.prop(settings, "preview_quality")
            if settings.preview_mode == "WINDOW":
                row = layout.row(align=True)
                row.operator("bul.open_preview_docked", icon="VIEW_CAMERA")
                row.operator("bul.open_preview_window", icon="WINDOW")
            else:
                layout.label(text="Coins : taille · Barre : déplacer")
            if preview.status:
                layout.label(text=preview.status)
        else:
            layout.operator("bul.open_preview_docked", text="Ouvrir la vue Unity", icon="VIEW_CAMERA")
        if not _paused:
            layout.operator("bul.stop", icon="PAUSE")
        else:
            layout.operator("bul.start", icon="LINKED")


_CLASSES = (
    BUL_Settings,
    BUL_OT_start,
    BUL_OT_stop,
    BUL_OT_open_preview_docked,
    BUL_OT_open_preview_window,
    BUL_OT_preview_interact,
    BUL_PT_panel,
)


def register():
    global _paused
    _paused = False
    if bpy.app.version < (5, 0, 0):
        raise RuntimeError("Blender Unity Live nécessite Blender 5.0 minimum")
    for cls in _CLASSES:
        bpy.utils.register_class(cls)
    bpy.types.Scene.bul_settings = PointerProperty(type=BUL_Settings)
    preview.ensure_editor_handler()
    wm = getattr(bpy.context, "window_manager", None)
    kc = wm.keyconfigs.addon if wm else None
    for km, kmi in _keymaps:
        km.keymap_items.remove(kmi)
    _keymaps.clear()
    if kc is not None:
        km = kc.keymaps.new(name="3D View", space_type="VIEW_3D")
        kmi = km.keymap_items.new("bul.preview_interact", "LEFTMOUSE", "PRESS", head=True)
        _keymaps.append((km, kmi))
    if not bpy.app.timers.is_registered(_timer):
        bpy.app.timers.register(_timer, first_interval=.1, persistent=True)
    for handlers, callback in ((bpy.app.handlers.depsgraph_update_post, _depsgraph_changed),
                               (bpy.app.handlers.undo_post, _undo_changed),
                               (bpy.app.handlers.redo_post, _undo_changed),
                               (bpy.app.handlers.load_pre, _file_loaded),
                               (bpy.app.handlers.save_pre, _save_pre)):
        if callback not in handlers:
            handlers.append(callback)


def unregister():
    _stop()
    preview.shutdown()
    for km, kmi in _keymaps:
        km.keymap_items.remove(kmi)
    _keymaps.clear()
    if bpy.app.timers.is_registered(_timer):
        bpy.app.timers.unregister(_timer)
    for handlers, callback in ((bpy.app.handlers.depsgraph_update_post, _depsgraph_changed),
                               (bpy.app.handlers.undo_post, _undo_changed),
                               (bpy.app.handlers.redo_post, _undo_changed),
                               (bpy.app.handlers.load_pre, _file_loaded),
                               (bpy.app.handlers.save_pre, _save_pre)):
        if callback in handlers:
            handlers.remove(callback)
    if hasattr(bpy.types.Scene, "bul_settings"):
        del bpy.types.Scene.bul_settings
    for cls in reversed(_CLASSES):
        bpy.utils.unregister_class(cls)