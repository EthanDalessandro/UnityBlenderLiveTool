using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BlenderUnityLive.Editor
{
    internal static class LiveLinkPreview
    {
        const double FrameInterval = .2;
        static bool enabled, reading, preferAsync;
        static int generation;
        static int width = 512;
        static double nextFrame;
        static Camera fallbackCamera;
        static Camera sceneViewMirror;
        static RenderTexture target;
        static Texture2D cpuTexture;
        static Task<string> encoding;
        static string lastStatus;

        internal static Camera SelectedCamera { get; set; }

        internal static void Configure(bool request, int requestedWidth)
        {
            if (!request) { Stop(); return; }
            width = Mathf.Clamp(requestedWidth, 256, 1280);
            if (!enabled) preferAsync = SystemInfo.supportsAsyncGPUReadback;
            enabled = true;
            nextFrame = 0;
            lastStatus = null;
        }

        internal static void Stop()
        {
            enabled = false;
            generation++;
            encoding = null;
            lastStatus = null;
            fallbackCamera = null;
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
            nextFrame = now + FrameInterval;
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
                int height = Mathf.Clamp(Mathf.RoundToInt(width / Mathf.Max(.1f, aspect)), 128, 960);
                PrepareTarget(width, height);
                Render(camera, target);
                if (preferAsync)
                {
                    int ticket = generation;
                    int frameWidth = target.width, frameHeight = target.height;
                    reading = true;
                    try
                    {
                        AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32, request =>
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
                                try { ReadOnMainThread(session); }
                                catch (Exception ex) { Status(transport, session, "Aperçu Unity : " + ex.Message); }
                                return;
                            }
                            StartEncoding(session, frameWidth, frameHeight, request.GetData<byte>().ToArray());
                        });
                    }
                    catch { reading = false; throw; }
                    EditorApplication.QueuePlayerLoopUpdate();
                }
                else ReadOnMainThread(session);
            }
            catch (Exception ex)
            {
                Status(transport, session, "Aperçu Unity : " + ex.Message);
                nextFrame = now + 2;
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
            target = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "Blender Unity Live Preview", hideFlags = HideFlags.HideAndDontSave,
                antiAliasing = 1, useMipMap = false
            };
            if (!target.Create()) throw new InvalidOperationException("Création de la texture impossible.");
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

        static void ReadOnMainThread(string session)
        {
            nextFrame = EditorApplication.timeSinceStartup + .5;
            if (cpuTexture == null)
                cpuTexture = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false, true)
                    { hideFlags = HideFlags.HideAndDontSave };
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = target;
                cpuTexture.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
                StartEncoding(session, target.width, target.height, cpuTexture.GetRawTextureData<byte>().ToArray());
            }
            finally { RenderTexture.active = previous; }
        }

        static void StartEncoding(string session, int w, int h, byte[] rgba)
        {
            lastStatus = null;
            encoding = Task.Run(() =>
            {
                using var bytes = new MemoryStream();
                using (var deflate = new DeflateStream(bytes, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    deflate.Write(rgba, 0, rgba.Length);
                return LiveLinkJson.Serialize(new SyncMessage
                {
                    type = "preview", session = session, previewWidth = w, previewHeight = h,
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

        static void ReleaseTargets()
        {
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
