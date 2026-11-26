"""Latest-frame buffer and display for Unity camera images."""
import base64
import zlib
from array import array

import bpy


def decode_frame(message):
    width = message.get("previewWidth")
    height = message.get("previewHeight")
    encoded = message.get("frame")
    if (type(width) is not int or type(height) is not int or not 256 <= width <= 640
            or not 128 <= height <= 480 or not isinstance(encoded, str) or len(encoded) > 2 * 1024 * 1024):
        raise ValueError("Image Unity invalide")
    size = width * height * 4
    compressed = base64.b64decode(encoded, validate=True)
    decoder = zlib.decompressobj(-zlib.MAX_WBITS)
    rgba = decoder.decompress(compressed, size + 1)
    if len(rgba) != size or not decoder.eof or decoder.unused_data:
        raise ValueError("Image Unity incomplète")
    return width, height, rgba


class CameraPreview:
    def __init__(self):
        self.handle = None
        self.scene_uid = None
        self.pending = None
        self.texture = None
        self.size = (0, 0)
        self.status = ""

    def subscribe(self, scene):
        uid = scene.session_uid if scene is not None else None
        if self.scene_uid != uid:
            self.clear()
            self.scene_uid = uid
        if self.handle is None and not bpy.app.background:
            self.handle = bpy.types.SpaceView3D.draw_handler_add(self.draw, (), "WINDOW", "POST_PIXEL")

    def clear(self):
        self.pending = self.texture = self.scene_uid = None
        self.status = ""
        if self.handle is not None:
            bpy.types.SpaceView3D.draw_handler_remove(self.handle, "WINDOW")
            self.handle = None

    def receive(self, scene, message):
        self.subscribe(scene)
        self.pending = decode_frame(message)
        self.status = ""

    def draw(self):
        scene = getattr(bpy.context, "scene", None)
        if scene is None or scene.session_uid != self.scene_uid or not scene.bul_settings.unity_preview:
            return
        import blf
        import gpu
        from gpu_extras.presets import draw_texture_2d

        if self.pending is not None:
            width, height, rgba = self.pending
            self.pending = None
            try:
                import numpy as np
                pixels = np.frombuffer(rgba, dtype=np.uint8).astype(np.float32)
                pixels *= 1 / 255
            except ImportError:
                pixels = array("f", (value / 255 for value in rgba))
            try:
                buffer = gpu.types.Buffer("FLOAT", len(pixels), pixels)
                self.texture = gpu.types.GPUTexture((width, height), format="RGBA8", data=buffer)
                self.size = width, height
            except (ValueError, TypeError, RuntimeError) as error:
                self.status = "Affichage Unity : " + str(error)
                return

        if self.texture is None or bpy.context.region is None:
            return
        width, height = self.size
        region = bpy.context.region
        display_width = min(width, max(1, region.width - 32), max(1, (region.height - 56) * width // height), 480)
        if display_width < 96:
            return
        display_height = display_width * height // width
        blend = gpu.state.blend_get()
        try:
            gpu.state.blend_set("NONE")
            draw_texture_2d(self.texture, (16, 24), display_width, display_height)
        finally:
            gpu.state.blend_set(blend)
        blf.color(0, 1, 1, 1, 1)
        blf.size(0, 13)
        blf.position(0, 16, 29 + display_height, 0)
        blf.draw(0, "APERÇU · CAMÉRA UNITY")


preview = CameraPreview()
