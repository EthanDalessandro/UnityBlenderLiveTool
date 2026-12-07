"""Latest-frame buffer and display for Unity camera images."""
import base64
import mmap
import time
import zlib
from array import array

import bpy

try:
    import numpy as np
except ImportError:
    np = None

from .protocol import MAX_PREVIEW_HEIGHT, MAX_PREVIEW_WIDTH, preview_size

SHM_SLOT_BYTES = MAX_PREVIEW_WIDTH * MAX_PREVIEW_HEIGHT * 4
SHM_TOTAL_BYTES = SHM_SLOT_BYTES * 2

PREVIEW_IMAGE_NAME = "Unity Camera Preview"
PREVIEW_STREAM_IMAGE_NAME = ".BUL_PreviewFrame"
MAX_PREVIEW_ENCODED = 8 * 1024 * 1024
OVERLAY_HEADER_HEIGHT = 22
OVERLAY_HANDLE_SIZE = 14
OVERLAY_MIN_WIDTH = 120
OVERLAY_MARGIN = 8


def decode_frame(message):
    width, height = preview_size(message)
    encoded = message.get("frame")
    fmt = message.get("previewFormat") or "deflate"
    size = width * height * 4
    if fmt == "rgba" and isinstance(encoded, (bytes, bytearray)) and len(encoded) == size:
        return "rgba", width, height, encoded
    if (not isinstance(encoded, str) or len(encoded) > MAX_PREVIEW_ENCODED
            or fmt not in {"jpg", "deflate"}):
        raise ValueError("Image Unity invalide")
    raw = base64.b64decode(encoded, validate=True)
    if fmt == "jpg":
        if len(raw) < 4 or raw[:2] != b"\xff\xd8":
            raise ValueError("Image JPEG Unity invalide")
        return "jpg", width, height, raw
    decoder = zlib.decompressobj(-zlib.MAX_WBITS)
    try:
        rgba = decoder.decompress(raw, size + 1)
    except zlib.error as error:
        raise ValueError("Image Unity invalide") from error
    if len(rgba) != size or not decoder.eof or decoder.unused_data:
        raise ValueError("Image Unity incomplète")
    return "rgba", width, height, rgba


def ensure_preview_image():
    image = bpy.data.images.get(PREVIEW_IMAGE_NAME)
    if image is None:
        image = bpy.data.images.new(PREVIEW_IMAGE_NAME, width=2, height=2, alpha=False)
    image.use_fake_user = False
    return image


def cleanup_stream_image():
    preview.invalidate_texture()
    image = bpy.data.images.get(PREVIEW_STREAM_IMAGE_NAME)
    if image is not None:
        bpy.data.images.remove(image)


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
        self.active_handle = None
        self._float_buf = None
        self._gpu_buf = None
        self._gpu_view = None
        self._last_frame = None
        self._overlay_layouts = {}
        self._batch_cache = {}
        self._pending_timing = None
        self.metrics = None
        self._shm_name = None
        self._shm_map = None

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
        self._float_buf = None
        self._gpu_buf = None
        self._gpu_view = None
        self._last_frame = None
        self._pending_timing = None
        self.metrics = None
        self._close_shm()
        self.size = (0, 0)
        self.status = ""
        self.active_handle = None
        cleanup_stream_image()
        if self.view3d_handle is not None:
            bpy.types.SpaceView3D.draw_handler_remove(self.view3d_handle, "WINDOW")
            self.view3d_handle = None
        tag_preview_areas(getattr(bpy.context, "window_manager", None), "WINDOW")

    def shutdown(self):
        self.clear()
        self._overlay_layouts.clear()
        dummy = bpy.data.images.get(PREVIEW_IMAGE_NAME)
        if dummy is not None and dummy.users == 0:
            bpy.data.images.remove(dummy)
        if self.image_handle is not None:
            bpy.types.SpaceImageEditor.draw_handler_remove(self.image_handle, "WINDOW")
            self.image_handle = None

    def invalidate_texture(self):
        self.texture = None
        self.pending = None
        self._float_buf = None
        self._gpu_buf = None
        self._gpu_view = None
        self._batch_cache.clear()

    def _close_shm(self):
        if self._shm_map is not None:
            try:
                self._shm_map.close()
            except (BufferError, ValueError, OSError):
                pass
            self._shm_map = None
        self._shm_name = None

    def _read_shm_view(self, name, offset, width, height):
        size = width * height * 4
        if offset + size > SHM_TOTAL_BYTES:
            raise ValueError("Décalage mémoire partagée invalide")
        if self._shm_map is None or self._shm_name != name:
            self._close_shm()
            self._shm_map = mmap.mmap(-1, SHM_TOTAL_BYTES, tagname=name, access=mmap.ACCESS_READ)
            self._shm_name = name
        return self._shm_map, offset, size

    def _prepare_rgba_buffer(self, width, height, payload, offset=0):
        """Convert uint8 RGBA directly into a reusable GPU float buffer outside POST_PIXEL."""
        if np is None or bpy.app.background:
            return None
        import gpu
        needed = width * height * 4
        if self._gpu_buf is None or len(self._gpu_buf) != needed:
            self._gpu_buf = gpu.types.Buffer("FLOAT", needed)
            self._gpu_view = np.frombuffer(self._gpu_buf, dtype=np.float32)
        np.multiply(
            np.frombuffer(payload, dtype=np.uint8, count=needed, offset=offset),
            np.float32(1.0 / 255.0),
            out=self._gpu_view,
        )
        return self._gpu_buf

    def receive(self, scene, message):
        self.subscribe(scene)
        t0 = time.perf_counter()
        stamp = message.get("stamp", 0.0)
        if stamp > 0.0:
            self._pending_timing = (
                stamp,
                float(message.get("unityWait", 0.0)),
                float(message.get("unityRender", 0.0)),
                float(message.get("unityReadback", 0.0)),
                t0 * 1000.0,
            )
        if message.get("previewFormat") == "shm":
            width, height = preview_size(message)
            name = message["previewShmName"]
            offset = message.get("previewShmOffset", 0)
            try:
                shm_map, offset, size = self._read_shm_view(name, offset, width, height)
                self._last_frame = ("shm", width, height, (name, offset))
                gpu_buf = self._prepare_rgba_buffer(width, height, shm_map, offset=offset)
                prep_ms = (time.perf_counter() - t0) * 1000.0
                if gpu_buf is not None:
                    self.pending = ("gpu_buf", width, height, gpu_buf, prep_ms)
                else:
                    self.pending = ("rgba", width, height, shm_map[offset:offset + size], prep_ms)
                self.status = ""
            except (ValueError, TypeError, RuntimeError, OSError) as error:
                self._close_shm()
                self.pending = None
                self.status = "Affichage Unity : " + str(error)
            return
        decoded = decode_frame(message)
        self._last_frame = decoded
        if decoded[0] == "jpg":
            _, width, height, payload = decoded
            try:
                self._stage_jpg_image(payload)
                self.pending = ("jpg_ready", width, height, None, (time.perf_counter() - t0) * 1000.0)
                self.status = ""
            except (ValueError, TypeError, RuntimeError) as error:
                self.pending = None
                self.status = "Affichage Unity : " + str(error)
            return
        _, width, height, payload = decoded
        try:
            gpu_buf = self._prepare_rgba_buffer(width, height, payload)
        except (ValueError, TypeError, RuntimeError):
            gpu_buf = None
        prep_ms = (time.perf_counter() - t0) * 1000.0
        if gpu_buf is not None:
            self.pending = ("gpu_buf", width, height, gpu_buf, prep_ms)
        else:
            self.pending = ("rgba", width, height, payload, prep_ms)
        self.status = ""

    def get_overlay_layout(self, scene):
        uid = scene.session_uid
        layout = self._overlay_layouts.get(uid)
        if layout is None:
            settings = scene.bul_settings
            layout = (
                settings.preview_overlay_x,
                settings.preview_overlay_y,
                settings.preview_overlay_width,
            )
            self._overlay_layouts[uid] = layout
        return layout

    def set_overlay_layout(self, scene, x, y, width):
        layout = (int(x), int(y), int(width))
        self._overlay_layouts[scene.session_uid] = layout
        settings = scene.bul_settings
        settings.preview_overlay_x = layout[0]
        settings.preview_overlay_y = layout[1]
        settings.preview_overlay_width = layout[2]

    def sync_overlay_to_scene(self, scene):
        if scene is None:
            return
        layout = self._overlay_layouts.get(scene.session_uid)
        if layout is None:
            return
        settings = scene.bul_settings
        if (settings.preview_overlay_x, settings.preview_overlay_y, settings.preview_overlay_width) != layout:
            settings.preview_overlay_x, settings.preview_overlay_y, settings.preview_overlay_width = layout

    def restore_after_undo(self, scene):
        self.sync_overlay_to_scene(scene)
        if (self._last_frame is None or scene is None or scene.session_uid != self.scene_uid
                or not scene.bul_settings.unity_preview):
            return
        fmt, width, height, payload = self._last_frame
        if fmt == "shm":
            name, offset = payload
            try:
                shm_map, offset, size = self._read_shm_view(name, offset, width, height)
                gpu_buf = self._prepare_rgba_buffer(width, height, shm_map, offset=offset)
                if gpu_buf is not None:
                    self.pending = ("gpu_buf", width, height, gpu_buf, 0.0)
                else:
                    self.pending = ("rgba", width, height, shm_map[offset:offset + size], 0.0)
            except (ValueError, TypeError, RuntimeError, OSError):
                self.pending = None
        elif fmt == "jpg":
            try:
                self._stage_jpg_image(payload)
                self.pending = ("jpg_ready", width, height, None, 0.0)
            except (ValueError, TypeError, RuntimeError) as error:
                self.pending = None
                self.status = "Affichage Unity : " + str(error)
        else:
            self.pending = (fmt, width, height, payload, 0.0)
        tag_preview_areas(getattr(bpy.context, "window_manager", None), scene.bul_settings.preview_mode)

    def _stage_jpg_image(self, payload):
        image = bpy.data.images.get(PREVIEW_STREAM_IMAGE_NAME)
        if image is None:
            image = bpy.data.images.new(PREVIEW_STREAM_IMAGE_NAME, width=2, height=2, alpha=False)
        image.use_fake_user = False
        image.pack(data=payload, data_len=len(payload))
        image.source = "FILE"
        try:
            image.colorspace_settings.name = "Non-Color"
        except (TypeError, ValueError):
            pass
        image.reload()

    def _record_metrics(self, prep_ms, upload_ms):
        timing = self._pending_timing
        if timing is None:
            return
        self._pending_timing = None
        stamp, unity_wait, unity_render, unity_readback, recv_ms = timing
        now_ms = time.perf_counter() * 1000.0
        e2e_ms = max(0.0, now_ms - stamp)
        transport_ms = max(0.0, recv_ms - stamp - unity_wait - unity_render - unity_readback)
        blender_ms = prep_ms + upload_ms
        self.metrics = (e2e_ms, unity_wait, unity_render, unity_readback, transport_ms, blender_ms)

    def _header_label(self, suffix=""):
        base = "APERÇU · CAMÉRA UNITY" + suffix
        if self.metrics is None:
            return base
        e2e, u_wait, u_render, u_readback, transport, blender = self.metrics
        return f"{base} · {e2e:.0f}ms (U {u_wait:.0f}+{u_render:.0f}+{u_readback:.0f} | T {transport:.0f} | B {blender:.0f})"

    def _upload_pending(self):
        if self.pending is None:
            return
        import gpu
        t0 = time.perf_counter()
        fmt, width, height, payload, prep_ms = self.pending
        self.pending = None
        if fmt == "jpg_ready":
            try:
                image = bpy.data.images.get(PREVIEW_STREAM_IMAGE_NAME)
                if image is None:
                    return
                self.texture = gpu.texture.from_image(image)
                self.size = width, height
                self._record_metrics(prep_ms, (time.perf_counter() - t0) * 1000.0)
            except (ValueError, TypeError, RuntimeError) as error:
                self.status = "Affichage Unity : " + str(error)
            return

        if fmt == "gpu_buf":
            try:
                self.texture = gpu.types.GPUTexture((width, height), format="RGBA8", data=payload)
                self.size = width, height
                self._record_metrics(prep_ms, (time.perf_counter() - t0) * 1000.0)
            except (ValueError, TypeError, RuntimeError) as error:
                self.status = "Affichage Unity : " + str(error)
            return

        # GPUTexture requires a FLOAT buffer even when the texture itself is RGBA8.
        if np is not None:
            needed = width * height * 4
            if self._float_buf is None or self._float_buf.size != needed:
                self._float_buf = np.empty(needed, dtype=np.float32)
            np.multiply(
                np.frombuffer(payload, dtype=np.uint8),
                np.float32(1.0 / 255.0),
                out=self._float_buf,
            )
            pixels = self._float_buf
        else:
            pixels = array("f", (value / 255 for value in payload))
        try:
            buffer = gpu.types.Buffer("FLOAT", len(pixels), pixels)
            self.texture = gpu.types.GPUTexture((width, height), format="RGBA8", data=buffer)
            self.size = width, height
            self._record_metrics(prep_ms, (time.perf_counter() - t0) * 1000.0)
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

    def overlay_rect(self, scene, region):
        if self.texture is None or region is None:
            return None
        tex_w, tex_h = self.size
        if tex_w <= 0 or tex_h <= 0:
            return None
        ox, oy, ow = self.get_overlay_layout(scene)
        max_w = min(
            region.width - OVERLAY_MARGIN * 2,
            (region.height - OVERLAY_MARGIN * 2 - OVERLAY_HEADER_HEIGHT) * tex_w / tex_h,
        )
        if max_w < 96:
            return None
        draw_w = min(int(round(max_w)), max(OVERLAY_MIN_WIDTH, ow))
        draw_h = max(1, int(round(draw_w * tex_h / tex_w)))
        max_x = max(OVERLAY_MARGIN, region.width - draw_w - OVERLAY_MARGIN)
        max_y = max(OVERLAY_MARGIN, region.height - draw_h - OVERLAY_HEADER_HEIGHT - OVERLAY_MARGIN)
        x = max(OVERLAY_MARGIN, min(ox, max_x))
        y = max(OVERLAY_MARGIN, min(oy, max_y))
        return x, y, draw_w, draw_h

    def hit_test_overlay(self, scene, region, mx, my):
        if (scene is None or scene.session_uid != self.scene_uid or not scene.bul_settings.unity_preview
                or scene.bul_settings.preview_mode != "VIEWPORT" or self.texture is None):
            return None
        rect = self.overlay_rect(scene, region)
        if rect is None:
            return None
        x, y, w, h = rect
        right = x + w
        top = y + h + OVERLAY_HEADER_HEIGHT
        hs = OVERLAY_HANDLE_SIZE
        pad = 4
        if x - pad <= mx <= x + hs and y - pad <= my <= y + hs:
            return "BL"
        if right - hs <= mx <= right + pad and y - pad <= my <= y + hs:
            return "BR"
        if x - pad <= mx <= x + hs and top - hs <= my <= top + pad:
            return "TL"
        if right - hs <= mx <= right + pad and top - hs <= my <= top + pad:
            return "TR"
        if x <= mx <= right and y + h <= my <= top:
            return "MOVE"
        return None

    def _cached_batch(self, shader, batch_for_shader, mode, coords):
        key = (mode, coords)
        batch = self._batch_cache.get(key)
        if batch is None:
            if len(self._batch_cache) >= 24:
                self._batch_cache.clear()
            batch = batch_for_shader(shader, mode, {"pos": coords})
            self._batch_cache[key] = batch
        return batch

    def _draw_quad(self, shader, batch_for_shader, x0, y0, x1, y1, color):
        batch = self._cached_batch(shader, batch_for_shader, "TRI_FAN", ((x0, y0), (x1, y0), (x1, y1), (x0, y1)))
        shader.bind()
        shader.uniform_float("color", color)
        batch.draw(shader)

    def draw_viewport(self):
        scene = getattr(bpy.context, "scene", None)
        if (scene is None or scene.session_uid != self.scene_uid or not scene.bul_settings.unity_preview
                or scene.bul_settings.preview_mode != "VIEWPORT"):
            return
        import blf
        import gpu
        from gpu_extras.batch import batch_for_shader
        from gpu_extras.presets import draw_texture_2d

        self._upload_pending()
        region = bpy.context.region
        rect = self.overlay_rect(scene, region)
        if rect is None:
            return
        x, y, w, h = rect
        top = y + h + OVERLAY_HEADER_HEIGHT
        shader = gpu.shader.from_builtin("UNIFORM_COLOR")

        blend = gpu.state.blend_get()
        try:
            gpu.state.blend_set("ALPHA")
            header_color = (0.16, 0.24, 0.34, 0.92) if self.active_handle == "MOVE" else (0.09, 0.09, 0.09, 0.85)
            self._draw_quad(shader, batch_for_shader, x, y + h, x + w, top, header_color)

            gpu.state.blend_set("NONE")
            draw_texture_2d(self.texture, (x, y), w, h)

            gpu.state.blend_set("ALPHA")
            border_batch = self._cached_batch(
                shader,
                batch_for_shader,
                "LINE_LOOP",
                ((x, y), (x + w, y), (x + w, top), (x, top)),
            )
            shader.bind()
            shader.uniform_float("color", (0.7, 0.7, 0.7, 0.45))
            border_batch.draw(shader)

            handle_size = 8
            corners = (
                ("BL", x, y),
                ("BR", x + w - handle_size, y),
                ("TL", x, top - handle_size),
                ("TR", x + w - handle_size, top - handle_size),
            )
            for name, hx, hy in corners:
                color = (0.35, 0.72, 1.0, 1.0) if self.active_handle == name else (0.9, 0.9, 0.9, 0.75)
                self._draw_quad(shader, batch_for_shader, hx, hy, hx + handle_size, hy + handle_size, color)
        finally:
            gpu.state.blend_set(blend)

        blf.color(0, 0.92, 0.92, 0.92, 1)
        blf.size(0, 11)
        blf.position(0, x + 8, y + h + 6, 0)
        blf.draw(0, self._header_label())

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
        self._draw_quad(shader, batch_for_shader, 0, 0, region.width, region.height, (0.11, 0.11, 0.11, 1.0))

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
            blf.draw(0, self._header_label(f" ({width}×{height})"))
        else:
            self._draw_centered_text(blf, region, self.status or "En attente de la caméra Unity…")


preview = CameraPreview()