using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BlenderUnityLive.Editor
{
    internal static class LiveLinkPreview
    {
        static readonly Quaternion ComponentRotation = Quaternion.Euler(90, 0, 0);
        const long RawBytesPerSecond = 256L * 1024 * 1024;
        const int SynchronousFps = 15;
        const int ReadbackFailureLimit = 2;
        const double ReadbackRetryDelay = 2;
        static bool enabled, preferAsync;
        static bool rawSupported;
        static bool fallbackStatusSent;
        static int generation;
        static int width = 640;
        static int targetFps = 30;
        static int jpegQuality = 82;
        static double nextFrame;
        static double retryAsyncAt;
        static int readbackFailures;
        static long captureId, lastReadback, lastPixels, lastSent;
        static Camera fallbackCamera;
        static Camera sceneViewMirror;
        static readonly CaptureBuffer[] captures = { new CaptureBuffer(), new CaptureBuffer() };
        static readonly byte[][] pixelPool = new byte[4][];
        static int pixelPoolIndex;
        static Texture2D cpuTexture;
        static Task<string> encoding;
        static PixelFrame? waitingForEncoding;
        static int encodingGeneration;
        static long encodingId;
        static string lastStatus;

        sealed class CaptureBuffer
        {
            internal bool InUse, RequestedMsaa;
            internal long ReadbackId;
            internal RenderTexture Target, Resolve;
        }

        readonly struct PixelFrame
        {
            internal readonly long Id;
            internal readonly int Width, Height;
            internal readonly byte[] Pixels;

            internal PixelFrame(long id, int width, int height, byte[] pixels)
            {
                Id = id;
                Width = width;
                Height = height;
                Pixels = pixels;
            }
        }

        internal static Camera SelectedCamera { get; set; }
        internal static bool IsEnabled => enabled;

        internal static void Configure(bool request, int requestedWidth, int requestedFps, int requestedQuality, bool supportsRaw)
        {
            if (!request) { Stop(); return; }
            width = Mathf.Clamp(requestedWidth, 256, 1920);
            targetFps = Mathf.Clamp(requestedFps > 0 ? requestedFps : 60, 5, 60);
            jpegQuality = Mathf.Clamp(requestedQuality > 0 ? requestedQuality : 82, 40, 95);
            rawSupported = supportsRaw;
            preferAsync = SystemInfo.supportsAsyncGPUReadback;
            retryAsyncAt = double.PositiveInfinity;
            readbackFailures = 0;
            fallbackStatusSent = false;
            enabled = true;
            generation++;
            waitingForEncoding = null;
            nextFrame = 0;
            lastStatus = null;
        }

        internal static void RequestImmediateFrame()
        {
            if (enabled) nextFrame = 0;
        }

        internal static void Stop()
        {
            enabled = false;
            generation++;
            encoding = null;
            waitingForEncoding = null;
            lastStatus = null;
            fallbackStatusSent = false;
            fallbackCamera = null;
            Release();
        }

        internal static void Tick(LocalTransport transport, string session)
        {
            if (!enabled) return;
            PumpEncoding(transport, session);

            double now = EditorApplication.timeSinceStartup;
            if (now < nextFrame) return;
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            CaptureBuffer capture = !captures[0].InUse ? captures[0] : (!captures[1].InUse ? captures[1] : null);
            if (capture == null) return;
            try
            {
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                {
                    Status(transport, session, "Aucun périphérique graphique Unity.");
                    nextFrame = now + 1;
                    return;
                }
                Camera camera = FindCamera(stage, out float aspect);
                if (camera == null)
                {
                    Status(transport, session, "Ouvrir une vue Scene ou choisir une caméra dans Unity.");
                    nextFrame = now + 1;
                    return;
                }
                if (!preferAsync && now >= retryAsyncAt)
                {
                    preferAsync = true;
                    readbackFailures = ReadbackFailureLimit - 1;
                }
                int fps = preferAsync ? targetFps : Math.Min(targetFps, SynchronousFps);
                double interval = 1.0 / fps;
                nextFrame = now + interval;
                int height = Mathf.Clamp(Mathf.RoundToInt(width / Mathf.Max(.1f, aspect) / 4f) * 4, 128, 1080);
                // Single-sampled target avoids MSAA 4x + Graphics.Blit overhead on every preview frame.
                PrepareTarget(capture, width, height, false);
                Render(camera, capture.Target);
                RenderTexture source = capture.Target;
                long id = ++captureId;
                if (preferAsync)
                    RequestReadback(transport, session, capture, source, id);
                else ReadOnMainThread(transport, session, source, id);
            }
            catch (Exception ex)
            {
                Status(transport, session, "Aperçu Unity : " + ex.Message);
                nextFrame = now + 2;
            }
        }

        static void RequestReadback(LocalTransport transport, string session, CaptureBuffer capture, RenderTexture source, long id)
        {
            int ticket = generation;
            int w = source.width, h = source.height;
            capture.InUse = true;
            capture.ReadbackId = id;
            try
            {
                // Each request retains its own render target until Unity delivers the callback.
                AsyncGPUReadback.Request(source, 0, TextureFormat.RGBA32, request =>
                {
                    if (capture.ReadbackId == id) capture.InUse = false;
                    if (ticket != generation || !enabled)
                    {
                        if (!enabled) ReleaseTargets(capture);
                        return;
                    }
                    if (request.hasError)
                    {
                        ReadbackFailed(transport, session, id);
                        return;
                    }
                    if (id > lastReadback)
                    {
                        lastReadback = id;
                        readbackFailures = 0;
                        fallbackStatusSent = false;
                    }
                    if (id > lastPixels)
                    {
                        var data = request.GetData<byte>();
                        byte[] rgba = RentPixelBuffer(data.Length);
                        data.CopyTo(rgba);
                        SendPixels(transport, session, new PixelFrame(id, w, h, rgba));
                    }
                });
            }
            catch (Exception)
            {
                if (capture.ReadbackId == id) capture.InUse = false;
                ReadbackFailed(transport, session, id);
            }
        }

        static void ReadbackFailed(LocalTransport transport, string session, long id)
        {
            if (id <= lastReadback) return;
            lastReadback = id;
            if (++readbackFailures < ReadbackFailureLimit || !preferAsync) return;
            preferAsync = false;
            retryAsyncAt = EditorApplication.timeSinceStartup + ReadbackRetryDelay;
            if (!fallbackStatusSent)
            {
                fallbackStatusSent = true;
                Status(transport, session, "Lecture GPU asynchrone indisponible. Aperçu ralenti temporairement.");
            }
        }

        static Camera FindCamera(PrefabStage stage, out float aspect)
        {
            bool InPrefab(Camera candidate) => stage == null || stage.IsPartOfPrefabContents(candidate.gameObject);

            if (SelectedCamera != null && SelectedCamera.gameObject.scene.isLoaded && InPrefab(SelectedCamera))
            {
                aspect = SelectedCamera.aspect;
                return SelectedCamera;
            }

            SceneView view = SceneView.lastActiveSceneView;
            if (view == null && SceneView.sceneViews.Count > 0)
                view = SceneView.sceneViews[0] as SceneView;
            if (view != null && view.camera != null)
            {
                aspect = view.camera.aspect > .1f ? view.camera.aspect : view.position.width / Mathf.Max(1f, view.position.height);
                return SyncSceneViewMirror(view.camera, stage);
            }

            var scene = stage != null ? stage.scene : SceneManager.GetActiveScene();
            Camera main = Camera.main;
            if (main != null && main.gameObject.scene == scene && InPrefab(main))
            {
                aspect = main.aspect;
                return main;
            }
            if (fallbackCamera != null && fallbackCamera.isActiveAndEnabled && fallbackCamera.gameObject.scene == scene && InPrefab(fallbackCamera))
            {
                aspect = fallbackCamera.aspect;
                return fallbackCamera;
            }
            foreach (var camera in Object.FindObjectsByType<Camera>(FindObjectsSortMode.None))
                if (camera.isActiveAndEnabled && camera.gameObject.scene == scene && InPrefab(camera))
                {
                    aspect = camera.aspect;
                    return fallbackCamera = camera;
                }
            aspect = 16f / 9f;
            return null;
        }

        static Camera SyncSceneViewMirror(Camera sceneCam, PrefabStage stage)
        {
            if (sceneViewMirror == null)
            {
                var go = new GameObject("Blender Unity Live SceneView Preview") { hideFlags = HideFlags.HideAndDontSave };
                sceneViewMirror = go.AddComponent<Camera>();
                sceneViewMirror.enabled = false;
            }
            sceneViewMirror.CopyFrom(sceneCam);
            sceneViewMirror.enabled = false;
            sceneViewMirror.cameraType = CameraType.Game;
            sceneViewMirror.targetTexture = null;
            sceneViewMirror.rect = new Rect(0, 0, 1, 1);
            sceneViewMirror.ResetAspect();
            sceneViewMirror.transform.SetPositionAndRotation(sceneCam.transform.position, sceneCam.transform.rotation);
            Scene sourceScene = sceneCam.scene;
            Scene renderScene = stage != null ? stage.scene : sourceScene;
            if (sceneViewMirror.scene != renderScene) sceneViewMirror.scene = renderScene;
            return sceneViewMirror;
        }

        internal static void ApplyViewportCamera(SyncMessage message, Matrix4x4 frame)
        {
            if (!enabled || SelectedCamera != null || EditorApplication.isFocused || message == null) return;
            if (!Finite(message.viewPosition, 3) || !Finite(message.viewRotation, 4) ||
                float.IsNaN(message.viewDistance) || float.IsInfinity(message.viewDistance) ||
                float.IsNaN(message.viewFov) || float.IsInfinity(message.viewFov) ||
                float.IsNaN(message.viewOrthoSize) || float.IsInfinity(message.viewOrthoSize))
                return;

            Quaternion rawRot = new Quaternion(message.viewRotation[0], message.viewRotation[1],
                message.viewRotation[2], message.viewRotation[3]);
            float sqr = rawRot.x * rawRot.x + rawRot.y * rawRot.y + rawRot.z * rawRot.z + rawRot.w * rawRot.w;
            if (sqr < 1e-10f) return;
            rawRot = new Quaternion(rawRot.x, rawRot.y, rawRot.z, rawRot.w).normalized;

            SceneView view = SceneView.lastActiveSceneView;
            if (view == null && SceneView.sceneViews.Count > 0) view = SceneView.sceneViews[0] as SceneView;
            if (view == null) return;

            Vector3 localPos = new Vector3(message.viewPosition[0], message.viewPosition[1], message.viewPosition[2]);
            Quaternion localRot = rawRot * ComponentRotation;
            Vector3 worldPos = frame.MultiplyPoint3x4(localPos);
            Vector3 forward = frame.MultiplyVector(localRot * Vector3.forward);
            Vector3 up = frame.MultiplyVector(localRot * Vector3.up);
            if (forward.sqrMagnitude < 1e-10f || up.sqrMagnitude < 1e-10f) return;

            Quaternion worldRot = Quaternion.LookRotation(forward.normalized, up.normalized);
            float frameScale = Mathf.Max(1e-4f, frame.lossyScale.magnitude / Mathf.Sqrt(3f));
            float distance = Mathf.Clamp(message.viewDistance * frameScale, 0.01f, 1e6f);

            view.orthographic = message.viewOrthographic;
            view.rotation = worldRot;
            if (!message.viewOrthographic)
            {
                float fov = Mathf.Clamp(message.viewFov > 1f ? message.viewFov : 60f, 5f, 170f);
                if (view.cameraSettings != null) view.cameraSettings.fieldOfView = fov;
                view.size = Mathf.Max(0.01f, distance * Mathf.Sin(fov * 0.5f * Mathf.Deg2Rad));
            }
            else
            {
                float orthoSize = Mathf.Clamp(message.viewOrthoSize * frameScale, 0.01f, 1e6f);
                view.size = orthoSize;
            }
            float actualDistance = view.cameraDistance > 0.001f ? view.cameraDistance : distance;
            view.pivot = worldPos + (worldRot * Vector3.forward) * actualDistance;
            view.Repaint();
        }

        static bool Finite(float[] values, int expected)
        {
            if (values == null || values.Length != expected) return false;
            for (int i = 0; i < expected; i++)
                if (float.IsNaN(values[i]) || float.IsInfinity(values[i])) return false;
            return true;
        }

        static void PrepareTarget(CaptureBuffer capture, int w, int h, bool requestMsaa)
        {
            if (capture.Target != null && capture.Target.IsCreated() && capture.Target.width == w && capture.Target.height == h &&
                capture.RequestedMsaa == requestMsaa && (capture.Target.antiAliasing == 1 ||
                (capture.Resolve != null && capture.Resolve.IsCreated()))) return;
            ReleaseTargets(capture);
            capture.RequestedMsaa = requestMsaa;
            var desc = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGB32, 24)
            {
                sRGB = true,
                useMipMap = false,
                autoGenerateMips = false,
                msaaSamples = requestMsaa ? 4 : 1
            };
            if (requestMsaa)
                desc.msaaSamples = Math.Max(1, Math.Min(4, SystemInfo.GetRenderTextureSupportedMSAASampleCount(desc)));
            capture.Target = new RenderTexture(desc)
            {
                name = "Blender Unity Live Preview",
                hideFlags = HideFlags.HideAndDontSave
            };
            if (!capture.Target.Create()) throw new InvalidOperationException("Création de la texture impossible.");
            if (capture.Target.antiAliasing > 1)
            {
                capture.Resolve = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "Blender Unity Live Preview Resolved",
                    hideFlags = HideFlags.HideAndDontSave,
                    antiAliasing = 1,
                    useMipMap = false
                };
                if (!capture.Resolve.Create()) throw new InvalidOperationException("Création de la texture résolue impossible.");
            }
        }

        static void Render(Camera camera, RenderTexture destination)
        {
            if (camera == null || !camera.gameObject.activeInHierarchy)
                throw new InvalidOperationException("Choisir une caméra active pour l'aperçu.");
            if (GraphicsSettings.currentRenderPipeline != null)
            {
                var request = new RenderPipeline.StandardRequest { destination = destination };
                if (!RenderPipeline.SupportsRenderRequest(camera, request))
                    throw new InvalidOperationException("Choisir une caméra compatible avec le rendu du pipeline actif.");
                RenderPipeline.SubmitRenderRequest(camera, request);
                return;
            }

            var previous = camera.targetTexture;
            try
            {
                camera.targetTexture = destination;
                camera.Render();
            }
            finally { camera.targetTexture = previous; }
        }

        static void ReadOnMainThread(LocalTransport transport, string session, RenderTexture source, long id)
        {
            nextFrame = EditorApplication.timeSinceStartup + 1.0 / Math.Min(targetFps, SynchronousFps);
            if (cpuTexture == null || cpuTexture.width != source.width || cpuTexture.height != source.height)
            {
                if (cpuTexture != null) Object.DestroyImmediate(cpuTexture);
                cpuTexture = new Texture2D(source.width, source.height, TextureFormat.RGBA32, false, true)
                    { hideFlags = HideFlags.HideAndDontSave };
            }
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = source;
                cpuTexture.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0, false);
                var data = cpuTexture.GetRawTextureData<byte>();
                byte[] rgba = RentPixelBuffer(data.Length);
                data.CopyTo(rgba);
                SendPixels(transport, session, new PixelFrame(id, source.width, source.height, rgba));
            }
            finally { RenderTexture.active = previous; }
        }

        static void SendPixels(LocalTransport transport, string session, PixelFrame frame)
        {
            lastPixels = frame.Id;
            if (rawSupported && (long)frame.Pixels.Length * targetFps <= RawBytesPerSecond)
            {
                waitingForEncoding = null;
                Publish(transport, frame.Id, LiveLinkJson.Serialize(new SyncMessage
                {
                    type = "preview", session = session, previewFormat = "rgba",
                    previewWidth = frame.Width, previewHeight = frame.Height
                }), frame.Pixels);
                return;
            }
            // Only keep the latest uncompressed image while the compression worker is busy.
            if (encoding != null) waitingForEncoding = frame;
            else StartEncoding(session, frame);
        }

        static void PumpEncoding(LocalTransport transport, string session)
        {
            if (encoding == null || !encoding.IsCompleted) return;
            var completed = encoding;
            encoding = null;
            if (completed.IsFaulted)
            {
                if (encodingGeneration == generation && encodingId > lastSent)
                    Status(transport, session, "Compression de l'aperçu impossible.");
                _ = completed.Exception;
            }
            else if (encodingGeneration == generation) Publish(transport, encodingId, completed.Result);
            if (waitingForEncoding is PixelFrame frame)
            {
                waitingForEncoding = null;
                if (frame.Id > lastSent) StartEncoding(session, frame);
            }
        }

        static void Publish(LocalTransport transport, long id, string header, byte[] pixels = null)
        {
            if (id <= lastSent) return;
            lastSent = id;
            lastStatus = null;
            transport.SendPreview(header, pixels);
        }

        static void StartEncoding(string session, PixelFrame frame)
        {
            int w = frame.Width, h = frame.Height;
            byte[] rgba = frame.Pixels;
            int quality = jpegQuality;
            encodingGeneration = generation;
            encodingId = frame.Id;
            encoding = Task.Run(() =>
            {
                byte[] jpg = ImageConversion.EncodeArrayToJPG(rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)w, (uint)h, 0, quality);
                if (jpg != null && jpg.Length > 0)
                {
                    return LiveLinkJson.Serialize(new SyncMessage
                    {
                        type = "preview", session = session, previewFormat = "jpg",
                        previewWidth = w, previewHeight = h,
                        frame = Convert.ToBase64String(jpg)
                    });
                }
                using var bytes = new MemoryStream();
                using (var deflate = new DeflateStream(bytes, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    deflate.Write(rgba, 0, rgba.Length);
                return LiveLinkJson.Serialize(new SyncMessage
                {
                    type = "preview", session = session, previewFormat = "deflate",
                    previewWidth = w, previewHeight = h,
                    frame = Convert.ToBase64String(bytes.GetBuffer(), 0, checked((int)bytes.Length))
                });
            });
        }

        static void Status(LocalTransport transport, string session, string text)
        {
            if (lastStatus == text) return;
            lastStatus = text;
            transport.SendPreview(LiveLinkJson.Serialize(new SyncMessage { type = "preview_status", session = session, status = text }));
        }

        static void ReleaseTargets(CaptureBuffer capture)
        {
            if (capture.Resolve != null) { capture.Resolve.Release(); Object.DestroyImmediate(capture.Resolve); capture.Resolve = null; }
            if (capture.Target != null) { capture.Target.Release(); Object.DestroyImmediate(capture.Target); capture.Target = null; }
        }

        static byte[] RentPixelBuffer(int byteCount)
        {
            ref byte[] slot = ref pixelPool[pixelPoolIndex];
            pixelPoolIndex = (pixelPoolIndex + 1) % pixelPool.Length;
            if (slot == null || slot.Length != byteCount) slot = new byte[byteCount];
            return slot;
        }

        static void Release()
        {
            foreach (CaptureBuffer capture in captures)
            {
                capture.InUse = false;
                capture.ReadbackId = 0;
                ReleaseTargets(capture);
            }
            Array.Clear(pixelPool, 0, pixelPool.Length);
            if (cpuTexture != null) { Object.DestroyImmediate(cpuTexture); cpuTexture = null; }
            if (sceneViewMirror != null) { Object.DestroyImmediate(sceneViewMirror.gameObject); sceneViewMirror = null; }
        }
    }
}
