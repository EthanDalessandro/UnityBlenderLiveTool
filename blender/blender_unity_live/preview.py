"""Latest-frame buffer and display for Unity camera images."""
import base64
import zlib
from array import array

import bpy

PREVIEW_IMAGE_NAME = "Unity Camera Preview"
MAX_PREVIEW_WIDTH = 1280
MAX_PREVIEW_HEIGHT = 960
MAX_PREVIEW_ENCODED = 6 * 1024 * 1024


def decode_frame(message):
    width = message.get("previewWidth")
    height = message.get("previewHeight")
    encoded = message.get("frame")
    if (type(width) is not int or type(height) is not int or not 256 <= width <= MAX_PREVIEW_WIDTH
            or not 128 <= height <= MAX_PREVIEW_HEIGHT or not isinstance(encoded, str) or len(encoded) > MAX_PREVIEW_ENCODED):
        raise ValueError("Image Unity invalide")
    size = width * height * 4
    compressed = base64.b64decode(encoded, validate=True)
    decoder = zlib.decompressobj(-zlib.MAX_WBITS)
    rgba = decoder.decompress(compressed, size + 1)
    if len(rgba) != size or not decoder.eof or decoder.unused_data:
        raise ValueError("Image Unity incomplète")
    return width, height, rgba


def ensure_preview_image():
    image = bpy.data.images.get(PREVIEW_IMAGE_NAME)
    if image is None:
        image = bpy.data.images.new(PREVIEW_IMAGE_NAME, width=2, height=2, alpha=False)
    image.use_fake_user = False
    return image


def is_preview_area(area):
    if area is None or area.type != "IMAGE_EDITOR":
        return False
    space = area.spaces.active
    image = getattr(space, "image", None)
    return image is not None and image.name == PREVIEW_IMAGE_NAME


def find_preview_area(window_manager):
    if window_manager is None:
        return None, None
    for window in window_manager.windows:
        screen = window.screen
        if screen is None:
            continue
        for area in screen.areas:
            if is_preview_area(area):
                return window, area
    return None, None


def configure_preview_area(area):
    area.type = "IMAGE_EDITOR"
    space = area.spaces.active
    if space is not None:
        space.image = ensure_preview_image()
        if hasattr(space, "show_region_toolbar"):
            space.show_region_toolbar = False
        if hasattr(space, "show_region_ui"):
            space.show_region_ui = False
    area.tag_redraw()


def tag_preview_areas(window_manager, mode):
    if window_manager is None:
        return
    for window in window_manager.windows:
        screen = window.screen
        if screen is None:
            continue
        for area in screen.areas:
            if mode == "VIEWPORT" and area.type == "VIEW_3D":
                area.tag_redraw()
            elif is_preview_area(area):
                area.tag_redraw()


class CameraPreview:
    def __init__(self):
        self.view3d_handle = None
        self.image_handle = None
        self.scene_uid = None
        self.pending = None
        self.texture = None
        self.size = (0, 0)
        self.status = ""

    def ensure_editor_handler(self):
        if self.image_handle is None and not bpy.app.background:
            self.image_handle = bpy.types.SpaceImageEditor.draw_handler_add(
                self.draw_editor, (), "WINDOW", "POST_PIXEL")

    def subscribe(self, scene):
        uid = scene.session_uid if scene is not None else None
        if self.scene_uid != uid:
            self.clear()
            self.scene_uid = uid
        if self.view3d_handle is None and not bpy.app.background:
            self.view3d_handle = bpy.types.SpaceView3D.draw_handler_add(
                self.draw_viewport, (), "WINDOW", "POST_PIXEL")
        self.ensure_editor_handler()

    def clear(self):
        self.pending = self.texture = self.scene_uid = None
        self.size = (0, 0)
        self.status = ""
        if self.view3d_handle is not None:
            bpy.types.SpaceView3D.draw_handler_remove(self.view3d_handle, "WINDOW")
            self.view3d_handle = None
        tag_preview_areas(getattr(bpy.context, "window_manager", None), "WINDOW")

    def shutdown(self):
        self.clear()
        if self.image_handle is not None:
            bpy.types.SpaceImageEditor.draw_handler_remove(self.image_handle, "WINDOW")
            self.image_handle = None

    def receive(self, scene, message):
        self.subscribe(scene)
        self.pending = decode_frame(message)
        self.status = ""

    def _upload_pending(self):
        if self.pending is None:
            return
        import gpu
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

    def _draw_centered_text(self, blf, region, text):
        blf.color(0, 0.78, 0.78, 0.78, 1.0)
        blf.size(0, 14)
        text_w, text_h = blf.dimensions(0, text)
        x = max(8, (region.width - text_w) * 0.5)
        y = max(8, (region.height - text_h) * 0.5)
        blf.position(0, x, y, 0)
        blf.draw(0, text)

    def draw_viewport(self):
        scene = getattr(bpy.context, "scene", None)
        if (scene is None or scene.session_uid != self.scene_uid or not scene.bul_settings.unity_preview
                or scene.bul_settings.preview_mode != "VIEWPORT"):
            return
        import blf
        import gpu
        from gpu_extras.presets import draw_texture_2d

        self._upload_pending()
        region = bpy.context.region
        if self.texture is None or region is None:
            return
        width, height = self.size
        display_width = min(width, max(1, region.width - 32), max(1, (region.height - 56) * width // height))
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

    def draw_editor(self):
        space = getattr(bpy.context, "space_data", None)
        region = getattr(bpy.context, "region", None)
        if space is None or space.type != "IMAGE_EDITOR" or region is None:
            return
        image = getattr(space, "image", None)
        if image is None or image.name != PREVIEW_IMAGE_NAME:
            return

        import blf
        import gpu
        from gpu_extras.batch import batch_for_shader
        from gpu_extras.presets import draw_texture_2d

        shader = gpu.shader.from_builtin("UNIFORM_COLOR")
        batch = batch_for_shader(
            shader,
            "TRI_FAN",
            {"pos": ((0, 0), (region.width, 0), (region.width, region.height), (0, region.height))},
        )
        shader.bind()
        shader.uniform_float("color", (0.11, 0.11, 0.11, 1.0))
        batch.draw(shader)

        scene = getattr(bpy.context, "scene", None)
        if scene is None or not scene.bul_settings.unity_preview:
            self._draw_centered_text(blf, region, "Aperçu caméra Unity désactivé")
            return

        if scene.session_uid == self.scene_uid:
            self._upload_pending()

        if self.texture is not None and scene.session_uid == self.scene_uid:
            width, height = self.size
            pad = 8
            header_h = 24
            avail_w = max(1, region.width - pad * 2)
            avail_h = max(1, region.height - pad * 2 - header_h)
            scale = min(avail_w / width, avail_h / height)
            draw_w = max(1, int(round(width * scale)))
            draw_h = max(1, int(round(height * scale)))
            x = (region.width - draw_w) // 2
            y = pad + (avail_h - draw_h) // 2
            blend = gpu.state.blend_get()
            try:
                gpu.state.blend_set("NONE")
                draw_texture_2d(self.texture, (x, y), draw_w, draw_h)
            finally:
                gpu.state.blend_set(blend)
            blf.color(0, 0.85, 0.85, 0.85, 1.0)
            blf.size(0, 12)
            blf.position(0, pad, region.height - header_h + 6, 0)
            blf.draw(0, f"APERÇU · CAMÉRA UNITY ({width}×{height})")
        else:
            self._draw_centered_text(blf, region, self.status or "En attente de la caméra Unity…")


preview = CameraPreview()
