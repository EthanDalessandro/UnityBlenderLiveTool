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
        const double IdleInterval = .25;
        const double ActiveWindow = 1.0;
        static bool enabled, reading, preferAsync;
        static bool allowMsaa = true;
        static int generation;
        static int width = 640;
        static int targetFps = 24;
        static int jpegQuality = 82;
        static double nextFrame;
        static double activeUntil;
        static Camera fallbackCamera;
        static Camera sceneViewMirror;
        static RenderTexture target;
        static RenderTexture resolvedTarget;
        static Texture2D cpuTexture;
        static Task<string> encoding;
        static string lastStatus;
        static Vector3 lastCamPos;
        static Quaternion lastCamRot;
        static float lastCamFov;
        static float lastCamOrthoSize;
        static bool lastCamOrtho;
        static bool hasLastCamPose;

        internal static Camera SelectedCamera { get; set; }

        internal static void NotifyActivity() => activeUntil = EditorApplication.timeSinceStartup + ActiveWindow;

        internal static void Configure(bool request, int requestedWidth, int requestedFps = 24, int requestedQuality = 82)
        {
            if (!request) { Stop(); return; }
            width = Mathf.Clamp(requestedWidth, 256, 1920);
            targetFps = Mathf.Clamp(requestedFps > 0 ? requestedFps : 24, 5, 30);
            jpegQuality = Mathf.Clamp(requestedQuality > 0 ? requestedQuality : 82, 40, 95);
            if (!enabled) preferAsync = SystemInfo.supportsAsyncGPUReadback;
            enabled = true;
            nextFrame = 0;
            lastStatus = null;
            NotifyActivity();
        }

        internal static void Stop()
        {
            enabled = false;
            generation++;
            encoding = null;
            lastStatus = null;
            fallbackCamera = null;
            hasLastCamPose = false;
            if (!reading) Release();
        }

        internal static void Tick(LocalTransport transport, string session)
        {
            if (!enabled || reading || transport.HasPendingSync) return;
            if (encoding != null)
            {
                if (!encoding.IsCompleted) return;
                var completed = encoding;
                encoding = null;
                if (completed.IsFaulted)
                {
                    Status(transport, session, "Compression de l’aperçu impossible.");
                    return;
                }
                transport.SendPreview(completed.Result);
            }

            double now = EditorApplication.timeSinceStartup;
            if (now < nextFrame) return;
            try
            {
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                {
                    Status(transport, session, "Aucun périphérique graphique Unity.");
                    nextFrame = now + 1;
                    return;
                }
                Camera camera = FindCamera(out float aspect);
                if (camera == null)
                {
                    Status(transport, session, "Ouvrir une vue Scene ou choisir une caméra dans Unity.");
                    nextFrame = now + 1;
                    return;
                }
                TrackCameraMotion(camera);
                nextFrame = now + (now < activeUntil ? 1.0 / targetFps : IdleInterval);
                int height = Mathf.Clamp(Mathf.RoundToInt(width / Mathf.Max(.1f, aspect)), 128, 1080);
                PrepareTarget(width, height);
                try
                {
                    Render(camera, target);
                }
                catch when (target.antiAliasing > 1)
                {
                    allowMsaa = false;
                    ReleaseTargets();
                    PrepareTarget(width, height);
                    Render(camera, target);
                }
                RenderTexture source = target;
                if (resolvedTarget != null)
                {
                    Graphics.Blit(target, resolvedTarget);
                    source = resolvedTarget;
                }
                if (preferAsync)
                {
                    int ticket = generation;
                    int frameWidth = source.width, frameHeight = source.height;
                    reading = true;
                    try
                    {
                        AsyncGPUReadback.Request(source, 0, TextureFormat.RGBA32, request =>
                        {
                            reading = false;
                            if (ticket != generation || !enabled)
                            {
                                if (!enabled) Release();
                                return;
                            }
                            if (request.hasError)
                            {
                                preferAsync = false;
                                Status(transport, session, "Lecture asynchrone indisponible. Aperçu ralenti.");
                                try { ReadOnMainThread(session, source); }
                                catch (Exception ex) { Status(transport, session, "Aperçu Unity : " + ex.Message); }
                                return;
                            }
                            StartEncoding(session, frameWidth, frameHeight, request.GetData<byte>().ToArray());
                        });
                    }
                    catch { reading = false; throw; }
                    EditorApplication.QueuePlayerLoopUpdate();
                }
                else ReadOnMainThread(session, source);
            }
            catch (Exception ex)
            {
                Status(transport, session, "Aperçu Unity : " + ex.Message);
                nextFrame = now + 2;
            }
        }

        static void TrackCameraMotion(Camera camera)
        {
            Vector3 pos = camera.transform.position;
            Quaternion rot = camera.transform.rotation;
            if (!hasLastCamPose ||
                (pos - lastCamPos).sqrMagnitude > 1e-6f ||
                Quaternion.Angle(rot, lastCamRot) > 0.05f ||
                Mathf.Abs(camera.fieldOfView - lastCamFov) > 0.05f ||
                camera.orthographic != lastCamOrtho ||
                Mathf.Abs(camera.orthographicSize - lastCamOrthoSize) > 1e-4f)
            {
                lastCamPos = pos;
                lastCamRot = rot;
                lastCamFov = camera.fieldOfView;
                lastCamOrtho = camera.orthographic;
                lastCamOrthoSize = camera.orthographicSize;
                hasLastCamPose = true;
                NotifyActivity();
            }
        }

        static Camera FindCamera(out float aspect)
        {
            if (SelectedCamera != null && SelectedCamera.gameObject.scene.isLoaded)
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
                return SyncSceneViewMirror(view.camera);
            }

            var scene = SceneManager.GetActiveScene();
            Camera main = Camera.main;
            if (main != null && main.gameObject.scene == scene)
            {
                aspect = main.aspect;
                return main;
            }
            if (fallbackCamera != null && fallbackCamera.isActiveAndEnabled && fallbackCamera.gameObject.scene == scene)
            {
                aspect = fallbackCamera.aspect;
                return fallbackCamera;
            }
            foreach (var camera in Object.FindObjectsByType<Camera>(FindObjectsSortMode.None))
                if (camera.isActiveAndEnabled && camera.gameObject.scene == scene)
                {
                    aspect = camera.aspect;
                    return fallbackCamera = camera;
                }
            aspect = 16f / 9f;
            return null;
        }

        static Camera SyncSceneViewMirror(Camera sceneCam)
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
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            sceneViewMirror.scene = sceneCam.scene.IsValid() ? sceneCam.scene : (stage != null ? stage.scene : default);
            return sceneViewMirror;
        }

        static void PrepareTarget(int w, int h)
        {
            if (target != null && target.width == w && target.height == h) return;
            ReleaseTargets();
            var desc = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGB32, 24)
            {
                sRGB = true,
                useMipMap = false,
                autoGenerateMips = false,
                msaaSamples = allowMsaa ? 4 : 1
            };
            desc.msaaSamples = allowMsaa
                ? Math.Max(1, Math.Min(4, SystemInfo.GetRenderTextureSupportedMSAASampleCount(desc)))
                : 1;
            target = new RenderTexture(desc)
            {
                name = "Blender Unity Live Preview",
                hideFlags = HideFlags.HideAndDontSave
            };
            if (!target.Create()) throw new InvalidOperationException("Création de la texture impossible.");
            if (target.antiAliasing > 1)
            {
                resolvedTarget = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "Blender Unity Live Preview Resolved",
                    hideFlags = HideFlags.HideAndDontSave,
                    antiAliasing = 1,
                    useMipMap = false
                };
                if (!resolvedTarget.Create()) throw new InvalidOperationException("Création de la texture résolue impossible.");
            }
        }

        static void Render(Camera camera, RenderTexture destination)
        {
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

        static void ReadOnMainThread(string session, RenderTexture source)
        {
            nextFrame = EditorApplication.timeSinceStartup + .5;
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
                StartEncoding(session, source.width, source.height, cpuTexture.GetRawTextureData<byte>().ToArray());
            }
            finally { RenderTexture.active = previous; }
        }

        static void StartEncoding(string session, int w, int h, byte[] rgba)
        {
            lastStatus = null;
            int quality = jpegQuality;
            encoding = Task.Run(() =>
            {
                FlipVerticalInPlace(rgba, w, h);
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
                FlipVerticalInPlace(rgba, w, h);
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

        static void FlipVerticalInPlace(byte[] rgba, int width, int height)
        {
            int rowBytes = width * 4;
            var row = new byte[rowBytes];
            for (int y = 0; y < height / 2; y++)
            {
                int topOffset = y * rowBytes;
                int bottomOffset = (height - 1 - y) * rowBytes;
                Buffer.BlockCopy(rgba, topOffset, row, 0, rowBytes);
                Buffer.BlockCopy(rgba, bottomOffset, rgba, topOffset, rowBytes);
                Buffer.BlockCopy(row, 0, rgba, bottomOffset, rowBytes);
            }
        }

        static void Status(LocalTransport transport, string session, string text)
        {
            if (lastStatus == text) return;
            lastStatus = text;
            transport.SendPreview(LiveLinkJson.Serialize(new SyncMessage { type = "preview_status", session = session, status = text }));
        }

        static void ReleaseTargets()
        {
            if (resolvedTarget != null) { resolvedTarget.Release(); Object.DestroyImmediate(resolvedTarget); resolvedTarget = null; }
            if (target != null) { target.Release(); Object.DestroyImmediate(target); target = null; }
            if (cpuTexture != null) { Object.DestroyImmediate(cpuTexture); cpuTexture = null; }
        }

        static void Release()
        {
            ReleaseTargets();
            if (sceneViewMirror != null) { Object.DestroyImmediate(sceneViewMirror.gameObject); sceneViewMirror = null; }
        }
    }
}
