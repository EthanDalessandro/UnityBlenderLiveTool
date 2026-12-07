using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BlenderUnityLive.Editor
{
    [InitializeOnLoad]
    public static class LiveLinkService
    {
        const string ResumeKey = "BlenderUnityLive.Resume";
        const string HistoryKey = "BlenderUnityLive.SessionHistory";
        const string PrefabHistoryIndex = HistoryKey + ".Prefabs";
        const int HistoryLimit = 8 * 1024 * 1024;
        const int MaxPreviewTransformObjects = 128;
        const double PrefabCleanupDelay = .65;
        const double PrefabAutoSaveDelay = .5;
        static readonly FieldInfo StageAutoSavePause = typeof(PrefabStage).GetField("m_TemporarilyDisableAutoSave",
            BindingFlags.Instance | BindingFlags.NonPublic);
        static LocalTransport transport;
        static LiveLinkCodec.ApplyWork import;
        static LiveLinkCodec.ProgressiveState streaming;
        static OutgoingStream outgoingStream;
        static bool peerBinaryMesh;
        static SyncMessage importingMessage;
        static Dictionary<string, RecordState> baseline = new Dictionary<string, RecordState>();
        static Dictionary<string, RecordState> verifyingRestart;
        static string session = Guid.NewGuid().ToString("N");
        static string remoteSession;
        static bool hello;
        static bool hasHistory;
        static int received;
        static int sequence;
        static string pending;
        static SyncMessage pendingMessage;
        static string currentSourceScene;
        static string rejectedScene;
        static string confirmedScene;
        static bool awaitingDirection;
        static bool pendingPushFromUnity;
        static bool pendingPushReplace = true;
        static Transform lastValidatedScope;
        static bool scopeWasAssigned;
        static PrefabStage inspectedStage;
        static GameObject inspectedPrefab;
        static string inspectedAssetPath, inspectedPrefabGuid, prefabSupportError;
        static bool suppressSceneAutoConnect;
        static double nextListen;
        static double nextTick;
        static double nextValidate;
        static double nextSave;
        static bool sceneDragHoverActive;
        static double sceneDragHoverUntil;
        static double lastRemoteActivity;
        static bool pendingImmediatePreview;
        static LiveLinkRoot savedPrefabToClean;
        static double prefabCleanupAt;
        static PrefabStage autoSavePausedStage;
        static double resumeAutoSaveAt;
        static bool canPausePrefabAutoSave = StageAutoSavePause?.FieldType == typeof(bool);
        static double connectedAt;
        static bool wantsRunning;
        static int port = 9876;
        static float interval = .1f;
        static int activeGestureGroup = -1;
        static double lastGestureTick;
        static bool gestureModalActive;
        static readonly HashSet<UnityEngine.Object> gestureRecordedUndo = new HashSet<UnityEngine.Object>();
        static readonly Dictionary<Transform, (Vector3 pos, Quaternion rot, Vector3 scale)> gestureStartTransforms =
            new Dictionary<Transform, (Vector3, Quaternion, Vector3)>();

        [Serializable]
        sealed class ReloadHistory
        {
            public string linkId, source, remote, session, summary, pending, rejected, error, scopePath;
            public string[] geometry;
            public int sequence, received;
        }

        public static LiveLinkRoot Root { get; private set; }
        public static Transform SyncScope => Root != null ? Root.syncScope : null;
        internal static bool IsScopeSingleObject => LiveLinkCodec.IncludeScopeSelf(Root);
        internal static int ScopeObjectCount => Root == null ? 0 : LiveLinkCodec.CountScopeObjects(Root, LiveLinkCodec.ActiveRoot(Root), IsInPrefabMode);
        public static bool IsRunning => transport != null;
        internal static bool IsRetryingListen => wantsRunning && transport == null && nextListen > 0;
        public static bool IsConnected => transport != null && transport.Connected;
        public static bool HasSnapshot { get; private set; }
        public static string LastError { get; private set; }
        public static int LinkedCount => baseline.Count;
        public static bool IsImporting => import != null;
        sealed class OutgoingStream
        {
            internal readonly List<(RecordState State, MeshRecord Mesh)> Meshes = new List<(RecordState, MeshRecord)>();
            internal readonly HashSet<string> KnownMeshes = new HashSet<string>();
            internal readonly bool BinaryMesh;
            internal int Cursor;

            internal OutgoingStream(Dictionary<string, RecordState> fresh, bool binaryMesh)
            {
                BinaryMesh = binaryMesh;
                foreach (var state in fresh.Values)
                    if (state.Record.kind == "MESH")
                        Meshes.Add((state, state.Record.mesh));
            }
        }

        public static bool IsStreaming => streaming != null || outgoingStream != null;
        internal static bool IsBusy => EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || IsImporting || IsStreaming;
        internal static bool IsAwaitingDirection => awaitingDirection;
        internal static bool IsPendingPushFromUnity => pendingPushFromUnity;
        public static int MeshesImported => streaming?.Applied.Count ?? 0;
        public static int MeshTotal => streaming?.Total ?? 0;
        public static bool IsSending => pending != null;
        public static int ImportedCount => import?.Applied ?? 0;
        public static int ImportTotal => import?.Total ?? 0;
        public static int Port => port;
        public static float Interval => interval;
        public static string PeerName { get; private set; }
        internal static bool CanImportFromBlender => !IsBusy && (rejectedScene != null || (IsConnected && HasSnapshot && currentSourceScene != null));
        internal static bool CanPushToBlender => !IsBusy && (!IsInPrefabMode || IsPrefabLinked);
        public static bool IsInPrefabMode => PrefabStageUtility.GetCurrentPrefabStage() != null;
        public static string CurrentPrefabName
        {
            get
            {
                PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
                if (stage == null) return "";
                string name = Path.GetFileNameWithoutExtension(stage.assetPath);
                return !string.IsNullOrEmpty(name) ? name : (stage.prefabContentsRoot != null ? stage.prefabContentsRoot.name : "");
            }
        }
        public static bool IsPrefabLinked => GetPrefabRoot(PrefabStageUtility.GetCurrentPrefabStage()) != null;
        internal static string PrefabLinkProblem => InspectPrefab(PrefabStageUtility.GetCurrentPrefabStage());

        static string InspectPrefab(PrefabStage stage)
        {
            if (stage == null) return null;
            string assetPath = stage.assetPath ?? "";
            string guid = string.IsNullOrEmpty(assetPath) ? "" : AssetDatabase.AssetPathToGUID(assetPath);
            if (inspectedStage == stage && inspectedAssetPath == assetPath && inspectedPrefabGuid == guid &&
                (inspectedPrefab != null || string.IsNullOrEmpty(assetPath)))
                return prefabSupportError;
            inspectedStage = stage;
            inspectedAssetPath = assetPath;
            if (string.IsNullOrEmpty(assetPath))
            {
                inspectedPrefab = null;
                inspectedPrefabGuid = "";
                return prefabSupportError = "Enregistrer le prefab dans Assets avant de le lier.";
            }
            inspectedPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            inspectedPrefabGuid = guid;
            if (inspectedPrefab != null && PrefabUtility.GetPrefabAssetType(inspectedPrefab) == PrefabAssetType.Variant)
                return prefabSupportError = "Les Prefab Variants ne peuvent pas être liés directement. Ouvrir le prefab de base.";
            if (inspectedPrefab == null || !Guid.TryParse(inspectedPrefabGuid, out _) ||
                !assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || PrefabUtility.IsPartOfImmutablePrefab(inspectedPrefab))
                return prefabSupportError = "Impossible de lier un prefab en lecture seule ou un prefab de modèle.";
            return prefabSupportError = null;
        }

        static LiveLinkRoot GetPrefabRoot(PrefabStage stage)
        {
            if (stage == null || stage.prefabContentsRoot == null || InspectPrefab(stage) != null ||
                !stage.prefabContentsRoot.TryGetComponent<LiveLinkRoot>(out var root)) return null;
            return string.IsNullOrEmpty(root.prefabAssetGuid) || root.prefabAssetGuid == inspectedPrefabGuid ? root : null;
        }

        static bool HasSceneRoot()
        {
            Scene scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) return false;
            foreach (GameObject go in scene.GetRootGameObjects())
                foreach (LiveLinkRoot root in go.GetComponentsInChildren<LiveLinkRoot>(true))
                    if (!PrefabUtility.IsPartOfPrefabInstance(root)) return true;
            return false;
        }

        internal static bool IsSceneAutoConnectSuppressed => !IsInPrefabMode && suppressSceneAutoConnect && !HasSceneRoot();

        static bool CanListenInCurrentContext()
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null) return GetPrefabRoot(stage) != null;
            return !suppressSceneAutoConnect || HasSceneRoot();
        }

        static string TargetName()
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            string baseName = stage != null ? CurrentPrefabName : SceneManager.GetActiveScene().name;
            return Root != null && Root.syncScope != null ? $"{baseName} · {Root.syncScope.name}" : baseName;
        }

        static void ResetContextForTargetChange()
        {
            FinalizeGesture();
            savedPrefabToClean = null;
            pendingImmediatePreview = false;
            StopTransport();
            ResetHistory();
            Root = null;
            nextListen = 0;
            nextValidate = 0;
            sceneDragHoverActive = false;
            sceneDragHoverUntil = 0;
            awaitingDirection = false;
            pendingPushFromUnity = false;
            pendingPushReplace = true;
            lastValidatedScope = null;
            scopeWasAssigned = false;
            inspectedStage = null;
            inspectedAssetPath = null;
            currentSourceScene = confirmedScene = rejectedScene = PeerName = null;
            LastError = "";
        }

        static LiveLinkService()
        {
            wantsRunning = SessionState.GetBool(ResumeKey, true);
            port = SessionState.GetInt(ResumeKey + ".Port", 9876);
            interval = SessionState.GetFloat(ResumeKey + ".Interval", .1f);
            EditorApplication.update += Tick;
            SceneView.duringSceneGui += OnSceneGUI;
            EditorApplication.focusChanged += OnEditorFocusChanged;
            EditorApplication.quitting += Stop;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.playModeStateChanged += PlayModeChanged;
            EditorSceneManager.activeSceneChangedInEditMode += ActiveSceneChanged;
            EditorSceneManager.sceneSaved += OnSceneSaved;
            EditorSceneManager.sceneClosed += OnSceneClosed;
            PrefabStage.prefabStageOpened += OnPrefabStageOpened;
            PrefabStage.prefabStageClosing += OnPrefabStageClosing;
            PrefabStage.prefabSaving += OnPrefabSaving;
            PrefabStage.prefabSaved += OnPrefabSaved;
            EditorApplication.delayCall += () =>
            {
                ProtectOpenTargets();
                if (transport == null && wantsRunning && !EditorApplication.isPlayingOrWillChangePlaymode && CanListenInCurrentContext()) Listen();
            };
        }

        static bool IsCanonicalTransform(Transform t)
            => t.localPosition.sqrMagnitude <= 1e-10f && Quaternion.Angle(t.localRotation, Quaternion.identity) <= .001f && (t.localScale - Vector3.one).sqrMagnitude <= 1e-10f;

        static void EnsureLinkId(LiveLinkRoot root, Scene scene)
        {
            if (Guid.TryParse(root.linkId, out _)) return;
            root.linkId = Guid.NewGuid().ToString("N");
            EditorUtility.SetDirty(root);
            EditorSceneManager.MarkSceneDirty(scene);
        }

        static void BindPrefabIdentity(PrefabStage stage, LiveLinkRoot root)
        {
            EnsureLinkId(root, stage.scene);
            bool inheritedCopy = !string.IsNullOrEmpty(root.prefabAssetGuid) && root.prefabAssetGuid != inspectedPrefabGuid;
            if (inheritedCopy)
            {
                root.linkId = Guid.NewGuid().ToString("N");
                root.sourceSceneId = "";
                root.prefabContainerId = "";
            }
            string containerId = LiveLinkAssetStore.ContainerId(root);
            var existing = LiveLinkAssetStore.FindExistingContainer(containerId);
            bool sharedContainer = existing != null && LiveLinkAssetStore.HasDirectExternalReference(existing.AssetPath, stage.assetPath,
                includeLoadedScenes: true);
            if (sharedContainer) root.prefabContainerId = Guid.NewGuid().ToString("N");
            if (root.prefabAssetGuid != inspectedPrefabGuid || sharedContainer)
            {
                root.prefabAssetGuid = inspectedPrefabGuid;
                EditorUtility.SetDirty(root);
                EditorSceneManager.MarkSceneDirty(stage.scene);
            }
        }

        static bool ValidPrefabTransform(PrefabStage stage)
        {
            InspectPrefab(stage);
            // In Context, the stage presents the instance pose while its asset retains the canonical frame.
            Transform transform = stage.mode == PrefabStage.Mode.InContext && inspectedPrefab != null
                ? inspectedPrefab.transform : stage.prefabContentsRoot.transform;
            return IsCanonicalTransform(transform);
        }

        public static LiveLinkRoot GetOrCreateRoot()
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null)
            {
                LiveLinkRoot prefabRoot = GetPrefabRoot(stage);
                if (prefabRoot == null) throw new InvalidOperationException("Ce prefab n'est pas lié à Blender.");
                if (!ValidPrefabTransform(stage)) throw new InvalidOperationException("La racine de l'asset prefab doit avoir position 0, rotation 0 et échelle 1.");
                if (Root != prefabRoot) BindPrefabIdentity(stage, prefabRoot);
                Root = prefabRoot;
                LiveLinkAssetStore.ProtectUsedSubAssets(Root);
                return Root;
            }

            Scene scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) throw new InvalidOperationException("Ouvrir une scène Unity avant de démarrer.");
            var roots = scene.GetRootGameObjects()
                .SelectMany(go => go.GetComponentsInChildren<LiveLinkRoot>(true))
                .Where(r => !PrefabUtility.IsPartOfPrefabInstance(r))
                .ToArray();
            if (roots.Length > 1) throw new InvalidOperationException("Plusieurs racines liées dans cette scène : conserver une seule racine LiveLinkRoot.");
            if (roots.Length == 1)
            {
                Root = roots[0];
                EnsureLinkId(Root, scene);
                LiveLinkAssetStore.ProtectUsedSubAssets(Root);
                return Root;
            }
            var rootObject = new GameObject("Blender Unity Live");
            SceneManager.MoveGameObjectToScene(rootObject, scene);
            Root = rootObject.AddComponent<LiveLinkRoot>();
            EnsureLinkId(Root, scene);
            return Root;
        }

        static void ApplyLiveTransform(SyncMessage message, double now)
        {
            if (!hello || !HasSnapshot || import != null || streaming != null || message == null ||
                message.protocol != 1 || message.source != "blender" || message.session != remoteSession ||
                pendingMessage != null || rejectedScene != null)
                return;
            ObjectRecord[] records = message.objects;
            if (records == null || records.Length == 0) return;

            bool prefab = IsInPrefabMode;
            if (prefab)
            {
                bool continueGesture = activeGestureGroup >= 0 && (message.modal || now - lastGestureTick < 0.4);
                if (!continueGesture && activeGestureGroup >= 0) FinalizeGesture();
                BeginOrContinueGesture(message.modal, now);
            }

            bool appliedAny = false;
            foreach (var incoming in records)
            {
                if (incoming == null || string.IsNullOrEmpty(incoming.id) ||
                    !baseline.TryGetValue(incoming.id, out var state) || state.Marker == null)
                    continue;
                Transform tr = state.Marker.transform;
                if (prefab) RecordGestureStartTransform(tr);
                if (!LiveLinkCodec.TryApplyLiveTransform(Root, state.Marker, incoming, state.Record.parentId, prefab,
                        prefab ? gestureRecordedUndo : null))
                    continue;
                // Re-capture through CaptureObject so baseline matches Unity's post-Transform floats bit-for-bit.
                var captured = LiveLinkCodec.CaptureObject(Root, state.Marker, includeGeometry: false, includeMaterials: false);
                captured.Geometry = state.Geometry;
                captured.Record.materials = state.Record.materials;
                baseline[incoming.id] = captured;
                appliedAny = true;
            }
            if (!appliedAny) return;
            if (prefab) PausePrefabAutoSave(now);
            if (prefab && activeGestureGroup >= 0 && gestureModalActive && !message.modal)
                FinalizeGesture();
            lastRemoteActivity = now;
            LiveLinkPreview.NoteRemoteChange(message, overwrite: true);
            pendingImmediatePreview = true;
            if (!LiveLinkPreview.IsEnabled || EditorApplication.isFocused)
                SceneView.RepaintAll();
        }

        static void ValidateRoot()
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            Scene target = stage != null ? stage.scene : SceneManager.GetActiveScene();
            if (Root == null || Root.gameObject.scene != target) throw new InvalidOperationException("La cible liée n'est plus active.");
            if (stage == null && PrefabUtility.IsPartOfPrefabInstance(Root))
                throw new InvalidOperationException("La racine liée est devenue une instance de Prefab. Ouvrir le Prefab pour le modifier ou décompacter l'instance.");
            if (stage != null && Root != GetPrefabRoot(stage)) throw new InvalidOperationException("Le prefab lié n'est plus ouvert.");
            Transform t = Root.transform;
            if (t.parent != null || !(stage != null ? ValidPrefabTransform(stage) : IsCanonicalTransform(t)))
                throw new InvalidOperationException("La racine liée doit rester à la racine (scène ou prefab), position 0, rotation 0, échelle 1.");
            string scopeProblem = LiveLinkCodec.ValidateSyncScope(Root, Root.syncScope, stage != null);
            if (scopeProblem != null) throw new InvalidOperationException(scopeProblem);
            if (hello && (Root.syncScope != lastValidatedScope || (scopeWasAssigned && Root.syncScope == null)))
                throw new InvalidOperationException("Le groupe cible Unity a changé ou été supprimé.");
        }

        public static void Start(int requestedPort = 9876, float requestedInterval = .1f)
        {
            if (requestedPort < 1024 || requestedPort > 65535) throw new ArgumentOutOfRangeException(nameof(requestedPort));
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            StopTransport();
            port = requestedPort;
            interval = Mathf.Clamp(requestedInterval, .05f, 2f);
            wantsRunning = true;
            suppressSceneAutoConnect = false;
            SessionState.SetBool(ResumeKey, true);
            SessionState.SetInt(ResumeKey + ".Port", port);
            SessionState.SetFloat(ResumeKey + ".Interval", interval);
            if (CanListenInCurrentContext()) Listen();
        }

        static int wakePending;
        static IntPtr editorHwnd;
        static uint mainThreadId;
        static volatile bool editorFocused = true;

        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint dwThreadId, EnumWindowsProc lpfn, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        static void RefreshEditorHwnd()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) return;
            if (mainThreadId == 0) mainThreadId = GetCurrentThreadId();
            if (editorHwnd != IntPtr.Zero && IsWindowVisible(editorHwnd)) return;
            IntPtr found = IntPtr.Zero;
            EnumThreadWindows(mainThreadId, (hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                found = hWnd;
                return false;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) editorHwnd = found;
        }

        static void WakeEditorFromTransport()
        {
            IntPtr hwnd = editorHwnd;
            if (hwnd == IntPtr.Zero || !LiveLinkPreview.IsEnabled || editorFocused) return;
            if (Interlocked.Exchange(ref wakePending, 1) != 0) return;
            PostMessage(hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
        }

        static void Listen()
        {
            if (transport != null) return;
            try
            {
                var candidate = new LocalTransport();
                candidate.OnWakeNeeded = WakeEditorFromTransport;
                try { candidate.Start(port); }
                catch { candidate.Dispose(); throw; }
                transport = candidate;
                LastError = "";
                nextListen = 0;
                nextTick = 0;
            }
            catch (Exception ex)
            {
                LastError = DescribeListenError(port, ex);
                nextListen = EditorApplication.timeSinceStartup + 2;
            }
        }

        static string DescribeListenError(int port, Exception error)
        {
            if (error is SocketException socket && socket.SocketErrorCode == SocketError.AddressAlreadyInUse)
                return $"Le port local {port} est déjà utilisé. Mettre l’autre liaison Unity en pause ou choisir le même port libre dans Unity et Blender.";
            return $"Écoute indisponible sur le port local {port}. {error.Message}";
        }

        public static void Stop()
        {
            if (IsRetryingListen) LastError = "";
            wantsRunning = false;
            nextListen = 0;
            SessionState.SetBool(ResumeKey, false);
            StopTransport();
        }

        static void StopTransport()
        {
            FinalizeGesture();
            pendingImmediatePreview = false;
            ResumePrefabAutoSave();
            LiveLinkPreview.Stop();
            EndImport();
            DiscardStagedPrefab();
            transport?.Dispose();
            transport = null;
            HasSnapshot = false;
            hello = false;
            LiveLinkCodec.SaveAssets();
        }

        static void ResetHistory()
        {
            streaming = null;
            outgoingStream = null;
            peerBinaryMesh = false;
            verifyingRestart = null;
            baseline = new Dictionary<string, RecordState>();
            LiveLinkMeshCache.Clear();
            hasHistory = false;
            remoteSession = null;
            received = sequence = 0;
            pending = null;
            pendingMessage = null;
        }

        static void BeforeReload()
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            SessionState.SetBool(ResumeKey, wantsRunning);
            RememberForReload();
            StopTransport();
        }

        static void OnSceneGUI(SceneView _)
        {
            Event evt = Event.current;
            if (evt == null) return;
            if (evt.type == EventType.DragUpdated)
            {
                if ((DragAndDrop.objectReferences?.Length ?? 0) > 0 || (DragAndDrop.paths?.Length ?? 0) > 0)
                {
                    sceneDragHoverActive = true;
                    sceneDragHoverUntil = EditorApplication.timeSinceStartup + 0.5;
                }
            }
            else if (evt.type == EventType.DragPerform || evt.type == EventType.DragExited)
            {
                sceneDragHoverActive = false;
                sceneDragHoverUntil = 0;
            }
        }

        static void PlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                RememberForReload();
                StopTransport();
            }
            else if (state == PlayModeStateChange.EnteredEditMode && wantsRunning && CanListenInCurrentContext()) Listen();
        }

        static void ActiveSceneChanged(Scene previous, Scene current)
        {
            ResetContextForTargetChange();
            if (HasSceneRoot()) suppressSceneAutoConnect = false;
            ProtectOpenTargets();
            if (wantsRunning && !EditorApplication.isPlayingOrWillChangePlaymode && CanListenInCurrentContext()) Listen();
        }

        static void OnPrefabSaving(GameObject _) => LiveLinkCodec.SaveAssets();

        static void OnEditorFocusChanged(bool focused)
        {
            editorFocused = focused;
            if (!focused) return;
            ResumePrefabAutoSave();
            nextTick = 0;
            nextValidate = 0;
            if (LiveLinkPreview.IsEnabled) SceneView.RepaintAll();
        }

        static void PausePrefabAutoSave(double now)
        {
            if (!canPausePrefabAutoSave || !EditorSettings.prefabModeAllowAutoSave || !LiveLinkPreview.IsEnabled || EditorApplication.isFocused) return;
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || stage.prefabContentsRoot != Root.gameObject) return;
            try
            {
                // The stage flag keeps manual saves available and leaves the project's Auto Save preference alone.
                if (autoSavePausedStage == stage)
                {
                    if (!(bool)StageAutoSavePause.GetValue(stage)) autoSavePausedStage = null;
                }
                else if (!(bool)StageAutoSavePause.GetValue(stage))
                {
                    StageAutoSavePause.SetValue(stage, true);
                    autoSavePausedStage = stage;
                }
                resumeAutoSaveAt = now + PrefabAutoSaveDelay;
            }
            catch (Exception) { canPausePrefabAutoSave = false; }
        }

        static void ResumePrefabAutoSave()
        {
            PrefabStage stage = autoSavePausedStage;
            if (stage == null) return;
            autoSavePausedStage = null;
            try { StageAutoSavePause.SetValue(stage, false); }
            catch (Exception) { canPausePrefabAutoSave = false; }
        }

        static void OnPrefabSaved(GameObject savedRoot)
        {
            if (IsBusy || savedRoot == null || !savedRoot.TryGetComponent<LiveLinkRoot>(out var root)) return;
            if (LiveLinkPreview.IsEnabled && root == Root)
            {
                savedPrefabToClean = root;
                prefabCleanupAt = EditorApplication.timeSinceStartup + PrefabCleanupDelay;
                return;
            }
            if (LiveLinkAssetStore.PruneUnusedSubAssets(root) > 0) LiveLinkCodec.SaveAssets();
        }

        static void CleanSavedPrefab(double now)
        {
            LiveLinkRoot root = savedPrefabToClean;
            if (root == null || now < prefabCleanupAt || IsBusy) return;
            savedPrefabToClean = null;
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || stage.prefabContentsRoot != root.gameObject) return;
            try
            {
                GameObject savedAsset = AssetDatabase.LoadAssetAtPath<GameObject>(stage.assetPath);
                if (savedAsset != null && LiveLinkAssetStore.PruneUnusedSubAssets(root, savedAsset) > 0)
                    LiveLinkCodec.SaveAssets();
            }
            catch (Exception ex) { Debug.LogWarning("Nettoyage Blender Unity Live : " + ex.Message); }
        }

        static void OnSceneSaved(Scene scene)
        {
            if (IsBusy || !scene.IsValid() || !scene.isLoaded) return;
            bool pruned = false;
            foreach (GameObject go in scene.GetRootGameObjects())
                foreach (LiveLinkRoot root in go.GetComponentsInChildren<LiveLinkRoot>(true))
                    if (!PrefabUtility.IsPartOfPrefabInstance(root) && LiveLinkAssetStore.PruneUnusedSubAssets(root) > 0)
                        pruned = true;
            if (pruned) LiveLinkCodec.SaveAssets();
        }

        static void OnSceneClosed(Scene scene) => LiveLinkAssetStore.ClearSessionProtection(scene);

        static void ProtectOpenTargets()
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null)
            {
                LiveLinkRoot prefabRoot = GetPrefabRoot(stage);
                if (prefabRoot != null) LiveLinkAssetStore.ProtectUsedSubAssets(prefabRoot);
                return;
            }
            Scene scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) return;
            foreach (GameObject go in scene.GetRootGameObjects())
                foreach (LiveLinkRoot root in go.GetComponentsInChildren<LiveLinkRoot>(true))
                    if (!PrefabUtility.IsPartOfPrefabInstance(root)) LiveLinkAssetStore.ProtectUsedSubAssets(root);
        }

        static void OnPrefabStageOpened(PrefabStage _)
        {
            ResetContextForTargetChange();
            ProtectOpenTargets();
            if (wantsRunning && !EditorApplication.isPlayingOrWillChangePlaymode && CanListenInCurrentContext()) Listen();
        }

        static void OnPrefabStageClosing(PrefabStage stage)
        {
            FinalizeGesture();
            RememberForReload();
            if (Root != null) LiveLinkAssetStore.ClearSessionProtection(Root);
            else if (stage?.prefabContentsRoot != null && stage.prefabContentsRoot.TryGetComponent<LiveLinkRoot>(out var stageRoot))
                LiveLinkAssetStore.ClearSessionProtection(stageRoot);
            suppressSceneAutoConnect = true;
            ResetContextForTargetChange();
            EditorApplication.delayCall += ResumeAfterStageChange;
        }

        static void ResumeAfterStageChange()
        {
            if (transport == null && wantsRunning && !EditorApplication.isPlayingOrWillChangePlaymode && CanListenInCurrentContext()) Listen();
        }

        public static void LinkCurrentPrefab()
        {
            if (IsBusy)
                throw new InvalidOperationException("Attendre la fin du mode Play, de la compilation ou de la synchronisation.");

            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || stage.prefabContentsRoot == null)
                throw new InvalidOperationException("Ouvrir un prefab en mode édition avant de le lier.");

            string problem = InspectPrefab(stage);
            if (problem != null) throw new InvalidOperationException(problem);

            if (!ValidPrefabTransform(stage))
                throw new InvalidOperationException("La racine du prefab doit avoir position 0, rotation 0, échelle 1 pour être liée à Blender.");

            if (stage.prefabContentsRoot.GetComponent<LiveLinkRoot>() == null &&
                stage.prefabContentsRoot.TryGetComponent<MeshFilter>(out _) &&
                stage.prefabContentsRoot.transform.childCount == 0 &&
                !EditorUtility.DisplayDialog("Lier ce Prefab à Blender",
                    "La racine de ce prefab contient déjà un MeshFilter. Les objets synchronisés depuis Blender seront ajoutés comme enfants de cette racine.\n\nContinuer ?",
                    "Lier", "Annuler"))
                return;

            LiveLinkRoot root = stage.prefabContentsRoot.GetComponent<LiveLinkRoot>();
            if (root == null) root = Undo.AddComponent<LiveLinkRoot>(stage.prefabContentsRoot);
            BindPrefabIdentity(stage, root);

            wantsRunning = true;
            SessionState.SetBool(ResumeKey, true);
            ResetContextForTargetChange();
            Root = root;
            Listen();
        }

        internal static bool ConfirmAndUnlinkCurrentPrefab()
        {
            if (!EditorUtility.DisplayDialog("Délier ce Prefab",
                "Les marqueurs Blender Unity Live seront retirés de ce prefab. Les maillages, matériaux et le GUID du prefab restent intacts.",
                "Délier", "Annuler"))
                return false;
            UnlinkCurrentPrefab();
            return true;
        }

        public static void UnlinkCurrentPrefab()
        {
            if (IsBusy)
                throw new InvalidOperationException("Attendre la fin du mode Play, de la compilation ou de la synchronisation.");

            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || stage.prefabContentsRoot == null)
                throw new InvalidOperationException("Aucun prefab ouvert en mode édition.");

            ResetContextForTargetChange();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Délier ce Prefab");

            GameObject contentsRoot = stage.prefabContentsRoot;
            foreach (Transform child in contentsRoot.transform)
                StripMarkersRecursive(child);

            if (contentsRoot.TryGetComponent<LiveLinkObject>(out var rootObjMarker))
                Undo.DestroyObjectImmediate(rootObjMarker);
            if (contentsRoot.TryGetComponent<LiveLinkGenerated>(out var rootGenMarker))
                Undo.DestroyObjectImmediate(rootGenMarker);
            if (contentsRoot.TryGetComponent<LiveLinkRoot>(out var rootMarker))
                Undo.DestroyObjectImmediate(rootMarker);

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(stage.scene);
        }

        static void StripMarkersRecursive(Transform current)
        {
            if (LiveLinkCodec.IsProtectedBranch(current, prefab: true)) return;
            if (current.TryGetComponent<LiveLinkGenerated>(out var generated))
                Undo.DestroyObjectImmediate(generated);
            if (current.TryGetComponent<LiveLinkObject>(out var objMarker))
                Undo.DestroyObjectImmediate(objMarker);
            foreach (Transform child in current)
                StripMarkersRecursive(child);
        }

        public static void SetSyncScope(Transform scope)
        {
            if (IsBusy)
                throw new InvalidOperationException("Attendre la fin du mode Play, de la compilation ou de la synchronisation.");

            GetOrCreateRoot();
            ValidateRoot();
            if (scope == Root.transform) scope = null;
            if (scope == Root.syncScope) return;

            string problem = LiveLinkCodec.ValidateSyncScope(Root, scope, IsInPrefabMode);
            if (problem != null) throw new InvalidOperationException(problem);

            Undo.RecordObject(Root, "Changer le groupe cible Blender Unity Live");
            Root.syncScope = scope;
            EditorUtility.SetDirty(Root);
            EditorSceneManager.MarkSceneDirty(Root.gameObject.scene);

            SessionState.EraseString(HistoryKeyForRoot());
            StopTransport();
            ResetHistory();
            rejectedScene = confirmedScene = null;
            awaitingDirection = false;
            pendingPushFromUnity = false;
            pendingPushReplace = true;
            lastValidatedScope = scope;
            scopeWasAssigned = scope != null;
            LastError = "";
            if (wantsRunning && !EditorApplication.isPlayingOrWillChangePlaymode && CanListenInCurrentContext()) Listen();
        }

        public static void ReplaceLinkFromBlender()
        {
            string target = rejectedScene ?? currentSourceScene;
            if (target == null) return;
            awaitingDirection = false;
            pendingPushFromUnity = false;
            pendingPushReplace = true;
            confirmedScene = target;
            transport?.Disconnect();
        }

        public static int PushLinkToBlender(bool replaceBlender = true)
        {
            if (IsBusy)
                throw new InvalidOperationException("Attendre la fin du mode Play, de la compilation ou de la synchronisation.");

            GetOrCreateRoot();
            ValidateRoot();
            Transform scopeRoot = LiveLinkCodec.ActiveRoot(Root);
            int enabledCount = LiveLinkCodec.EnsureReadableMeshes(scopeRoot, prefab: IsInPrefabMode,
                includeSelf: LiveLinkCodec.IncludeScopeSelf(Root));

            awaitingDirection = false;
            pendingPushFromUnity = true;
            pendingPushReplace = replaceBlender;
            confirmedScene = null;
            rejectedScene = null;
            LastError = "";
            if (transport != null && transport.Connected)
                transport.Disconnect();
            else if (transport == null)
            {
                wantsRunning = true;
                suppressSceneAutoConnect = false;
                SessionState.SetBool(ResumeKey, true);
                Listen();
            }
            return enabledCount;
        }

        static string ScopeIdentifier(LiveLinkRoot root)
        {
            if (root == null || root.syncScope == null) return "";
            var parts = new List<string>();
            for (Transform t = root.syncScope; t != null; t = t.parent)
                parts.Add($"{t.GetSiblingIndex()}:{t.name}");
            parts.Reverse();
            return string.Join("/", parts);
        }

        static string HistoryKeyForRoot() => string.IsNullOrEmpty(Root.prefabAssetGuid) || !IsInPrefabMode
            ? HistoryKey : HistoryKey + "." + Root.prefabAssetGuid;

        static void RememberForReload()
        {
            if (Root == null || !hasHistory) return;
            if (import != null || streaming != null || pending?.Length > HistoryLimit) return;
            string key = HistoryKeyForRoot();
            var records = new List<ObjectRecord>(baseline.Count);
            var geometry = new List<string>(baseline.Count);
            foreach (var state in baseline.Values)
            {
                ObjectRecord record = state.Record;
                records.Add(new ObjectRecord
                {
                    id = record.id, name = record.name, kind = record.kind, parentId = record.parentId, visible = record.visible,
                    position = record.position, rotation = record.rotation, scale = record.scale, light = record.light,
                    camera = record.camera, materials = record.materials
                });
                geometry.Add(state.Geometry ?? "");
            }
            var history = new ReloadHistory
            {
                linkId = Root.linkId, source = Root.sourceSceneId, session = session, remote = remoteSession,
                received = received, sequence = sequence, pending = pending, rejected = rejectedScene, error = LastError,
                scopePath = ScopeIdentifier(Root),
                summary = LiveLinkJson.Serialize(new SyncMessage { session = session, objects = records.ToArray() }),
                geometry = geometry.ToArray()
            };
            string json = JsonUtility.ToJson(history);
            if (json.Length > HistoryLimit) return;
            SessionState.SetString(key, json);
            if (key == HistoryKey) return;
            var recent = SessionState.GetString(PrefabHistoryIndex, "").Split(' ')
                .Where(item => item.Length > 0 && item != key).Prepend(key).ToArray();
            foreach (string stale in recent.Skip(6)) SessionState.EraseString(stale);
            SessionState.SetString(PrefabHistoryIndex, string.Join(" ", recent.Take(6)));
        }

        static void RestoreHistory(SyncMessage message)
        {
            if (hasHistory) return;
            string key = HistoryKeyForRoot();
            bool prefab = key != HistoryKey;
            string json = SessionState.GetString(key, "");
            if (json.Length == 0) return;
            var history = JsonUtility.FromJson<ReloadHistory>(json);
            if (history == null || history.linkId != Root.linkId || history.source != message.sceneId ||
                (history.scopePath ?? "") != ScopeIdentifier(Root) ||
                (!prefab && history.remote != message.session) || !Guid.TryParse(history.session, out _)) return;
            var records = LiveLinkJson.Parse(history.summary).objects ?? Array.Empty<ObjectRecord>();
            if (history.geometry?.Length != records.Length) return;
            var restored = new Dictionary<string, RecordState>(records.Length);
            for (int i = 0; i < records.Length; i++)
                restored.Add(records[i].id, new RecordState { Record = records[i], Geometry = history.geometry[i] });
            if (prefab && !PrefabMatchesSnapshot(restored)) return;
            baseline = restored;
            session = history.session;
            remoteSession = history.remote;
            received = history.received;
            sequence = history.sequence;
            pending = string.IsNullOrEmpty(history.pending) ? null : history.pending;
            pendingMessage = pending == null ? null : LiveLinkJson.Parse(pending);
            rejectedScene = string.IsNullOrEmpty(history.rejected) ? null : history.rejected;
            LastError = history.error;
            hasHistory = true;
            if (!prefab) SessionState.EraseString(key);
        }

        static bool PrefabMatchesSnapshot(Dictionary<string, RecordState> snapshot)
        {
            var current = LiveLinkCodec.Capture(Root, registerMissing: false);
            if (current.Count != snapshot.Count) return false;
            foreach (var pair in current)
                if (!snapshot.TryGetValue(pair.Key, out var previous) || pair.Value.Geometry != previous.Geometry ||
                    !pair.Value.HasSameMetadata(previous) || !pair.Value.HasSameMaterials(previous)) return false;
            return true;
        }

        public static int AdoptSelection()
        {
            if (!HasSnapshot || !IsConnected || IsImporting) throw new InvalidOperationException("Attendre la fin de l'import Blender avant d'ajouter des objets Unity.");
            GetOrCreateRoot();
            ValidateRoot();
            Transform scopeRoot = LiveLinkCodec.ActiveRoot(Root);
            GameObject[] selected = Selection.gameObjects;
            var chosen = new HashSet<GameObject>(selected);
            var toAdopt = new List<GameObject>();
            foreach (GameObject go in selected)
            {
                if (go == scopeRoot.gameObject || go.transform.IsChildOf(scopeRoot) || scopeRoot.IsChildOf(go.transform) ||
                    go.GetComponent<LiveLinkGenerated>() != null || go.GetComponent<LiveLinkRoot>() != null ||
                    go.GetComponentInChildren<LiveLinkRoot>(true) != null || PrefabUtility.IsPartOfPrefabInstance(go)) continue;
                if (EditorUtility.IsPersistent(go) || go.scene != Root.gameObject.scene) continue;
                bool parentSelected = false;
                for (Transform p = go.transform.parent; p != null; p = p.parent) if (chosen.Contains(p.gameObject)) parentSelected = true;
                if (parentSelected) continue;
                toAdopt.Add(go);
            }
            int enabledCount = LiveLinkCodec.EnsureReadableMeshes(toAdopt, prefab: false);
            foreach (GameObject go in toAdopt)
                Undo.SetTransformParent(go.transform, scopeRoot, "Lier à Blender");
            LiveLinkCodec.Discover(Root);
            EditorSceneManager.MarkSceneDirty(Root.gameObject.scene);
            nextTick = 0;
            return enabledCount;
        }

        static void Tick()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling) return;
            editorFocused = EditorApplication.isFocused;
            Interlocked.Exchange(ref wakePending, 0);
            RefreshEditorHwnd();
            double now = EditorApplication.timeSinceStartup;
            pendingImmediatePreview = false;
            if (autoSavePausedStage != null && now >= resumeAutoSaveAt) ResumePrefabAutoSave();
            if (transport == null)
            {
                if (wantsRunning && CanListenInCurrentContext() && now >= nextListen) Listen();
                CleanSavedPrefab(now);
                return;
            }
            if (!CanListenInCurrentContext())
            {
                StopTransport();
                return;
            }
            try
            {
                bool prefab = IsInPrefabMode;
                bool validatedThisTick = false;
                if (hello && now >= nextValidate)
                {
                    ValidateRoot();
                    validatedThisTick = true;
                    nextValidate = now + Math.Max(interval, 0.25);
                }
                if (!string.IsNullOrEmpty(transport.Error)) { LastError = transport.Error; transport.Error = null; }
                // Finish applying the current message before processing further deltas or sending changes.
                if (import != null)
                {
                    AdvanceImport(now);
                    return;
                }
                if (activeGestureGroup >= 0 && now - lastGestureTick >= 0.4)
                    FinalizeGesture();
                int handled = 0;
                while (handled++ < 16 && transport.TryRead(out var incoming))
                {
                    if (incoming.Kind == LocalTransport.EventKind.Connected)
                    {
                        LiveLinkPreview.Stop();
                        HasSnapshot = false; hello = false;
                        connectedAt = now;
                        continue;
                    }
                    if (incoming.Kind == LocalTransport.EventKind.Disconnected)
                    {
                        ResumePrefabAutoSave();
                        LiveLinkPreview.Stop();
                        DiscardStagedPrefab();
                        HasSnapshot = false; hello = false;
                        continue;
                    }
                    SyncMessage message = incoming.Message;
                    if (message == null || message.protocol != 1 || message.source != "blender" || !Guid.TryParse(message.session, out _)) throw new ArgumentException("Message Blender incompatible.");
                    if (message.type == "hello")
                    {
                        if (hello) throw new ArgumentException("Initialisation reçue deux fois.");
                        AcceptHello(message);
                        continue;
                    }
                    if (!hello || message.session != remoteSession) throw new ArgumentException("Session Blender incompatible.");
                    if (message.type == "preview_request")
                    {
                        LiveLinkPreview.Configure(message.previewEnabled, message.previewWidth, message.previewFps,
                            message.previewQuality, message.previewFormat == "rgba");
                        if (!message.previewEnabled) ResumePrefabAutoSave();
                        continue;
                    }
                    if (message.type == "preview_camera")
                    {
                        if (LiveLinkPreview.ApplyViewportCamera(message, LiveLinkCodec.ScopeFrameMatrix(Root)))
                        {
                            lastRemoteActivity = now;
                            LiveLinkPreview.NoteRemoteChange(message);
                        }
                        continue;
                    }
                    if (message.type == "ack") { AcceptAck(message.received); continue; }
                    if (message.type == "notice") { Suspend(message.status, send: false); continue; }
                    if (rejectedScene != null && !HasSnapshot) continue;
                    if (message.type != "sync") throw new ArgumentException("Message Blender inattendu.");
                    if (message.sequence > 0 && message.sequence <= received) { SendAck(); continue; }
                    if (message.sequence != received + 1) throw new ArgumentException("Séquence Blender interrompue.");
                    connectedAt = now;
                    if (message.phase == "complete")
                    {
                        if (streaming == null || message.full || (message.objects?.Length ?? 0) != 0 || (message.deleted?.Length ?? 0) != 0)
                            throw new ArgumentException("Fin d'import inattendue.");
                        if (streaming.Applied.Count != streaming.Total)
                            throw new ArgumentException("Import incomplet : tous les maillages annoncés doivent être reçus.");
                        SyncMessage layout = streaming.PrefabLayout;
                        streaming = null;
            outgoingStream = null;
            peerBinaryMesh = false;
                        if (layout != null)
                        {
                            layout.phase = null;
                            layout.sequence = message.sequence;
                            BeginImport(layout, null, now, deferPreview: true);
                            if (import != null) return;
                            continue;
                        }
                        received = message.sequence;
                        HasSnapshot = hasHistory = true;
                        SendAck();
                        continue;
                    }
                    Dictionary<string, LiveLinkObject> markers = null;
                    bool transformOnly = false;
                    if (message.phase == "layout")
                    {
                        if (!message.full || message.meshTotal < 0 || (message.deleted?.Length ?? 0) != 0 ||
                            message.meshTotal != (message.objects?.Count(record => record?.kind == "MESH") ?? 0) ||
                            (message.objects?.Any(record => record == null || record.mesh != null || record.materials != null ||
                                record.meshRef != null || record.materialRef != null) ?? false))
                            throw new ArgumentException("Hiérarchie progressive invalide.");
                        streaming = new LiveLinkCodec.ProgressiveState(message.meshTotal, prefab ? message : null, incoming.Bytes);
                        if (prefab)
                        {
                            HasSnapshot = false;
                            received = message.sequence;
                            SendAck();
                            continue;
                        }
                    }
                    else if (message.phase == "geometry")
                    {
                        if (streaming == null || message.full || (message.deleted?.Length ?? 0) != 0)
                            throw new ArgumentException("Lot de géométrie inattendu.");
                        if (prefab)
                        {
                            streaming.StageBatch(message.objects ?? Array.Empty<ObjectRecord>(), incoming.Bytes);
                            received = message.sequence;
                            SendAck();
                            continue;
                        }
                    }
                    else
                    {
                        if (message.phase != null || streaming != null || (!HasSnapshot && !message.full))
                            throw new ArgumentException("Attente d'une scène Blender complète.");
                        if (!message.full)
                        {
                            if (LiveLinkPreview.IsEnabled || prefab)
                                markers = FindTransformMarkers(message, prefab);
                            transformOnly = markers != null;
                            markers ??= LiveLinkCodec.Discover(Root, registerMissing: !prefab);
                            if (!PrepareChanges(message, markers)) return;
                        }
                    }
                    if (!validatedThisTick && hello)
                    {
                        ValidateRoot();
                        validatedThisTick = true;
                        nextValidate = now + Math.Max(interval, 0.25);
                    }
                    BeginImport(message, markers, now, transformOnly, deferPreview: true);
                    if (import != null) return;
                }
                if (IsConnected && !HasSnapshot && rejectedScene == null && now - connectedAt > (IsStreaming ? 120 : 30))
                    throw new InvalidOperationException("Aucun lot Blender reçu dans le délai imparti.");
                if (HasSnapshot && IsConnected && pending == null && outgoingStream != null)
                    PumpOutgoingStream();
                if (HasSnapshot && IsConnected && pending == null && outgoingStream == null && now >= nextTick)
                {
                    bool blenderActive = !EditorApplication.isFocused && LiveLinkPreview.IsEnabled && (now - lastRemoteActivity) < 0.5;
                    if (blenderActive)
                    {
                        nextTick = now + 0.5;
                    }
                    else
                    {
                        double effectiveInterval = (!EditorApplication.isFocused && LiveLinkPreview.IsEnabled)
                            ? Math.Max(interval, 0.5)
                            : interval;
                        if (sceneDragHoverActive && DragAndDrop.visualMode == DragAndDropVisualMode.None && now >= sceneDragHoverUntil)
                            sceneDragHoverActive = false;
                        if (sceneDragHoverActive || now < sceneDragHoverUntil)
                        {
                            nextTick = now + Math.Min(effectiveInterval, 0.1);
                        }
                        else
                        {
                            nextTick = now + effectiveInterval;
                            if (!validatedThisTick && hello)
                            {
                                ValidateRoot();
                                validatedThisTick = true;
                                nextValidate = now + Math.Max(interval, 0.25);
                            }
                            SendChanges();
                        }
                    }
                }
                if (transport.TryTakeLiveTransform(out var liveTransform))
                    ApplyLiveTransform(liveTransform, now);
                if (pendingImmediatePreview)
                {
                    pendingImmediatePreview = false;
                    LiveLinkPreview.RequestImmediateFrame();
                }
                RefreshPreviewAndAssets(now);
                CleanSavedPrefab(now);
                // Unity idles its editor loop while unfocused; keep it ticking while Blender is driving the preview.
                if (LiveLinkPreview.IsEnabled && !EditorApplication.isFocused && now - lastRemoteActivity < 1.0)
                    EditorApplication.QueuePlayerLoopUpdate();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                bool activePrefab = hello && IsInPrefabMode;
                bool failedPrefabCommit = import != null && activePrefab;
                EndImport();
                if (failedPrefabCommit)
                {
                    FinalizeGesture(forceRevert: true);
                    ResetHistory();
                }
                else if (streaming != null)
                {
                    streaming = null;
            outgoingStream = null;
            peerBinaryMesh = false;
                    hasHistory = false;
                }
                if (activePrefab)
                    Suspend(ex.Message, send: true);
                else
                {
                    HasSnapshot = false;
                    hello = false;
                    transport?.Disconnect();
                }
                Debug.LogWarning("Blender Unity Live : " + ex.Message);
            }
        }

        static void BeginImport(SyncMessage message, Dictionary<string, LiveLinkObject> markers, double now, bool transformOnly = false, bool deferPreview = false)
        {
            if (message.full && verifyingRestart != null)
            {
                ObjectRecord[] records = message.objects ?? Array.Empty<ObjectRecord>();
                var previous = verifyingRestart;
                verifyingRestart = null;
                LiveLinkCodec.Validate(message, LiveLinkCodec.Discover(Root, registerMissing: false),
                    LiveLinkCodec.ActiveRoot(Root), LiveLinkCodec.IncludeScopeSelf(Root));
                var geometry = new Dictionary<MeshRecord, string>();
                if (!PrefabMatchesSnapshot(previous) || records.Length != previous.Count || records.Select(record => record?.id).Distinct().Count() != records.Length ||
                    records.Any(record => record?.id == null || !previous.TryGetValue(record.id, out var state) ||
                        !LiveLinkCodec.SnapshotObjectMatches(record, state, geometry)))
                {
                    Suspend("Blender et le prefab divergent. Ouvrir le fichier correspondant ou confirmer la reprise depuis Blender.", send: true);
                    return;
                }
                baseline = previous;
                received = message.sequence;
                CommitSource();
                HasSnapshot = hasHistory = true;
                SendAck();
                return;
            }

            if (IsInPrefabMode && transformOnly && !message.full)
            {
                bool continueGesture = activeGestureGroup >= 0 && (message.modal || now - lastGestureTick < 0.4);
                if (!continueGesture && activeGestureGroup >= 0) FinalizeGesture();
                BeginOrContinueGesture(message.modal, now);
                import = new LiveLinkCodec.ApplyWork(Root, message, RememberRemoteChange, streaming, markers, transformOnly,
                    gestureRecordedUndo, RecordGestureStartTransform);
            }
            else
            {
                FinalizeGesture();
                import = new LiveLinkCodec.ApplyWork(Root, message, RememberRemoteChange, streaming, markers, transformOnly);
            }
            importingMessage = message;
            if (!message.full) PausePrefabAutoSave(now);
            if (message.full)
            {
                baseline.Clear();
                HasSnapshot = false;
            }
            AdvanceImport(now, deferPreview);
        }

        static void AcceptHello(SyncMessage message)
        {
            var reply = new SyncMessage { type = "hello", session = session, live = 1, progressive = 1, previewCamera = 1, binaryMesh = 1, sceneName = TargetName() };
            string previousSource = currentSourceScene;
            currentSourceScene = message.sceneId;
            if (message.live != 1 || !Guid.TryParse(message.sceneId, out _))
            {
                LastError = "Mettre à jour le module Blender avec cette version du lien.";
                reply.status = LastError;
                rejectedScene = currentSourceScene;
                transport.Send(LiveLinkJson.Serialize(reply));
                return;
            }

            var previousRoot = Root;
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            LiveLinkRoot stageRoot = GetPrefabRoot(stage);
            bool legacyPrefab = stageRoot != null && string.IsNullOrEmpty(stageRoot.prefabAssetGuid) &&
                !string.IsNullOrEmpty(stageRoot.sourceSceneId);
            GetOrCreateRoot();
            ValidateRoot();
            lastValidatedScope = Root.syncScope;
            scopeWasAssigned = lastValidatedScope != null;
            reply.sceneName = TargetName();
            if (previousRoot != Root) ResetHistory();
            PeerName = (message.sceneName ?? "Blender");
            peerBinaryMesh = message.binaryMesh == 1;
            bool prefab = IsInPrefabMode;
            reply.sceneId = prefab ? Root.prefabAssetGuid : Root.linkId;

            if (pendingPushFromUnity)
            {
                bool replaceBlender = pendingPushReplace;
                pendingPushFromUnity = false;
                pendingPushReplace = true;
                if (message.unityInit != 1)
                {
                    LastError = "Mettre à jour le module Blender pour envoyer une scène Unity vers Blender.";
                    reply.status = LastError;
                    rejectedScene = currentSourceScene;
                    transport.Send(LiveLinkJson.Serialize(reply));
                    return;
                }
                SessionState.EraseString(HistoryKeyForRoot());
                ResetHistory();
                session = Guid.NewGuid().ToString("N");
                peerBinaryMesh = message.binaryMesh == 1;
                var fresh = LiveLinkCodec.Capture(Root, registerMissing: true, recordUndo: prefab);
                if (message.progressive == 1)
                {
                    var stream = new OutgoingStream(fresh, peerBinaryMesh);
                    var layout = fresh.Values.Select(state =>
                    {
                        ObjectRecord r = state.Record;
                        return new ObjectRecord
                        {
                            id = r.id, name = r.name, kind = r.kind, parentId = r.parentId,
                            position = r.position, rotation = r.rotation, scale = r.scale, visible = r.visible,
                            light = r.light, camera = r.camera
                        };
                    }).ToArray();
                    var layoutMsg = new SyncMessage
                    {
                        session = session, sequence = 1, phase = "layout",
                        full = replaceBlender, meshTotal = stream.Meshes.Count,
                        objects = layout, deleted = Array.Empty<string>()
                    };
                    string layoutJson = LiveLinkJson.Serialize(layoutMsg);
                    if (System.Text.Encoding.UTF8.GetByteCount(layoutJson) + 1 > LocalTransport.MaxFrameBytes)
                    {
                        LastError = "La hiérarchie Unity dépasse la limite de 64 Mio : cibler un groupe plus petit.";
                        reply.status = LastError;
                        rejectedScene = currentSourceScene;
                        transport.Send(LiveLinkJson.Serialize(reply));
                        return;
                    }
                    foreach (var state in fresh.Values) state.Record.mesh = null;
                    rejectedScene = confirmedScene = null;
                    CommitSource();
                    remoteSession = message.session;
                    hello = true;
                    LastError = "";
                    reply.resume = false;
                    reply.session = session;
                    reply.received = 0;
                    reply.initialSource = replaceBlender ? "unity" : "unity_add";
                    baseline = fresh;
                    outgoingStream = stream;
                    sequence = 1;
                    pending = layoutJson;
                    pendingMessage = layoutMsg;
                    HasSnapshot = true;
                    hasHistory = true;
                    transport.Send(LiveLinkJson.Serialize(reply));
                    transport.Send(pending);
                    return;
                }
                var snapshot = new SyncMessage
                {
                    session = session,
                    sequence = 1,
                    full = replaceBlender,
                    objects = fresh.Values.Select(state => state.Record).ToArray(),
                    deleted = Array.Empty<string>()
                };
                string serialized = LiveLinkJson.Serialize(snapshot);
                if (System.Text.Encoding.UTF8.GetByteCount(serialized) + 1 > LocalTransport.MaxFrameBytes)
                {
                    LastError = "Le contenu Unity dépasse la limite de 64 Mio par message : cibler un groupe plus petit.";
                    reply.status = LastError;
                    rejectedScene = currentSourceScene;
                    transport.Send(LiveLinkJson.Serialize(reply));
                    return;
                }
                rejectedScene = confirmedScene = null;
                CommitSource();
                remoteSession = message.session;
                hello = true;
                LastError = "";
                reply.resume = false;
                reply.session = session;
                reply.received = 0;
                reply.initialSource = replaceBlender ? "unity" : "unity_add";
                baseline = fresh;
                sequence = 1;
                pending = serialized;
                pendingMessage = snapshot;
                HasSnapshot = true;
                hasHistory = true;
                transport.Send(LiveLinkJson.Serialize(reply));
                transport.Send(pending);
                return;
            }

            RestoreHistory(message);
            bool sameSource = Root.sourceSceneId == message.sceneId;
            bool sameSession = (sameSource || (prefab && previousSource == message.sceneId)) && remoteSession == message.session;
            bool replace = confirmedScene == message.sceneId;
            bool resume = !replace && sameSession && (hasHistory || streaming != null) && message.resume &&
                (string.IsNullOrEmpty(message.resumeSession) || message.resumeSession == session);
            Dictionary<string, RecordState> restart = null;
            if (prefab && !resume && !replace && (sameSource || legacyPrefab))
            {
                if (verifyingRestart != null) restart = verifyingRestart;
                else if (!hasHistory && !sameSession) restart = LiveLinkCodec.Capture(Root, registerMissing: false);
                else if (hasHistory && pending == null && PrefabMatchesSnapshot(baseline)) restart = baseline;
            }
            if (!replace && rejectedScene == message.sceneId)
            {
                reply.status = awaitingDirection
                    ? "Connecté · Choisir le sens dans Unity"
                    : (LastError ?? "Liaison suspendue.");
                transport.Send(LiveLinkJson.Serialize(reply));
                return;
            }
            if (!resume && !replace && restart == null)
            {
                rejectedScene = message.sceneId;
                awaitingDirection = true;
                LastError = "";
                reply.status = "Connecté · Choisir le sens dans Unity";
                transport.Send(LiveLinkJson.Serialize(reply));
                return;
            }

            awaitingDirection = false;
            rejectedScene = confirmedScene = null;
            if (!resume)
            {
                if (!prefab || replace) SessionState.EraseString(HistoryKeyForRoot());
                ResetHistory();
                verifyingRestart = restart;
                session = Guid.NewGuid().ToString("N");
                if (!prefab) CommitSource();
            }
            else AcceptAck(message.received, allowZero: true);
            remoteSession = message.session;
            hello = true;
            HasSnapshot = resume && streaming == null;
            LastError = "";
            reply.resume = resume;
            reply.session = session;
            reply.received = received;
            transport.Send(LiveLinkJson.Serialize(reply));
            if (resume && pending != null) transport.Send(pending);
        }

        static void CommitSource()
        {
            if (Root.sourceSceneId == currentSourceScene) return;
            Root.sourceSceneId = currentSourceScene;
            EditorUtility.SetDirty(Root);
            EditorSceneManager.MarkSceneDirty(Root.gameObject.scene);
        }

        static void AcceptAck(int revision, bool allowZero = false)
        {
            if (revision < (allowZero ? 0 : 1) || revision > sequence) throw new ArgumentException("Accusé de réception Unity invalide.");
            if (revision == sequence) { pending = null; pendingMessage = null; }
        }

        static void SendAck() => transport.Send(LiveLinkJson.Serialize(new SyncMessage { type = "ack", session = session, received = received }));

        static void Suspend(string reason, bool send)
        {
            pendingImmediatePreview = false;
            ResumePrefabAutoSave();
            LiveLinkPreview.Stop();
            DiscardStagedPrefab();
            verifyingRestart = null;
            awaitingDirection = false;
            rejectedScene = currentSourceScene;
            LastError = string.IsNullOrEmpty(reason) ? "Liaison suspendue." : reason;
            HasSnapshot = false;
            if (send) transport.Send(LiveLinkJson.Serialize(new SyncMessage { type = "notice", session = session, status = LastError }));
        }

        static void DiscardStagedPrefab()
        {
            if (streaming == null) return;
            streaming = null;
            outgoingStream = null;
            peerBinaryMesh = false;
            hasHistory = false;
        }

        static readonly string[] ModelFields = { "name", "kind", "parentId", "position", "rotation", "scale", "visible", "camera", "light", "mesh", "materials" };

        static Dictionary<string, LiveLinkObject> FindTransformMarkers(SyncMessage message, bool prefab)
        {
            ObjectRecord[] objects = message.objects;
            if (objects == null || objects.Length == 0 || objects.Length > MaxPreviewTransformObjects ||
                (message.deleted?.Length ?? 0) != 0) return null;

            Transform scopeRoot = LiveLinkCodec.ActiveRoot(Root);
            bool includeSelf = LiveLinkCodec.IncludeScopeSelf(Root);
            var markers = new Dictionary<string, LiveLinkObject>(objects.Length);
            foreach (ObjectRecord record in objects)
            {
                if (record?.id == null || record.fields == null || record.fields.Length == 0 ||
                    record.fields.Any(field => !IsTransform(field)) || !baseline.TryGetValue(record.id, out var state)) return null;
                LiveLinkObject marker = state.Marker;
                if (marker == null || marker.id != record.id) return null;
                Transform current = marker.transform;
                string parentId = "";
                if (!includeSelf || current != scopeRoot)
                {
                    Transform parent = current.parent;
                    if (parent == null) return null;
                    if (includeSelf || parent != scopeRoot)
                    {
                        if (!parent.TryGetComponent<LiveLinkObject>(out var linkedParent)) return null;
                        parentId = linkedParent.id;
                    }
                }
                if (parentId != (record.parentId ?? "")) return null;

                // Recheck the live ancestor chain. A cached reference may have been moved under a nested Prefab or outside the link.
                Transform stopAt = includeSelf ? scopeRoot.parent : scopeRoot;
                while (current != stopAt)
                {
                    if (current == null || LiveLinkCodec.IsProtectedBranch(current, prefab: prefab) ||
                        current.TryGetComponent<LiveLinkGenerated>(out _) || !current.TryGetComponent<LiveLinkObject>(out var linked) ||
                        string.IsNullOrEmpty(linked.id) || !baseline.TryGetValue(linked.id, out var linkedState) || linkedState.Marker != linked)
                        return null;
                    if (markers.ContainsKey(linked.id)) break;
                    markers.Add(linked.id, linked);
                    if (includeSelf && current == scopeRoot) break;
                    current = current.parent;
                }
            }
            return markers;
        }

        static bool PrepareChanges(SyncMessage message, Dictionary<string, LiveLinkObject> markers)
        {
            foreach (var incoming in message.objects ?? Array.Empty<ObjectRecord>())
            {
                if (!markers.TryGetValue(incoming.id, out var marker))
                {
                    if (baseline.ContainsKey(incoming.id) || HasPending(incoming.id, null))
                    {
                        Suspend("Conflit sur l’objet supprimé dans Unity : " + incoming.name, send: true);
                        return false;
                    }
                    continue;
                }
                var mask = incoming.fields;
                if (mask != null && (mask.Length > ModelFields.Length || mask.Any(field => !ModelFields.Contains(field))))
                    throw new ArgumentException("Champs Blender invalides.");
                bool geometry = mask == null || mask.Contains("mesh");
                bool materials = mask == null || mask.Contains("materials");
                if (geometry && marker.TryGetComponent<MeshFilter>(out var filter)) LiveLinkMeshCache.Invalidate(filter.sharedMesh);
                var local = LiveLinkCodec.CaptureObject(Root, marker, geometry, materials);
                baseline.TryGetValue(incoming.id, out var previous);
                if (HasPending(incoming.id, mask) || previous == null ||
                    Overlap(mask, local.ChangedFields(previous, geometry && local.Geometry != previous.Geometry,
                        materials && !local.HasSameMaterials(previous))))
                {
                    Suspend("Modifications en conflit : " + incoming.name, send: true);
                    return false;
                }
                if (mask != null) UseLocalForOtherFields(incoming, local.Record);
            }
            foreach (string id in message.deleted ?? Array.Empty<string>())
            {
                if (!markers.TryGetValue(id, out var marker)) continue;
                var local = LiveLinkCodec.CaptureObject(Root, marker);
                if (HasPending(id, null) || !baseline.TryGetValue(id, out var previous) || local.Geometry != previous.Geometry ||
                    !local.HasSameMetadata(previous) || !local.HasSameMaterials(previous))
                {
                    Suspend("Conflit avec la suppression de : " + local.Record.name, send: true);
                    return false;
                }
            }
            return true;
        }

        static bool HasPending(string id, string[] fields)
        {
            if (pendingMessage == null) return false;
            if (pendingMessage.deleted.Contains(id)) return true;
            return pendingMessage.objects.Any(record => record.id == id && Overlap(fields, record.fields));
        }

        static bool Overlap(string[] a, string[] b)
        {
            if (a?.Length == 0 || b?.Length == 0) return false;
            if (a == null || b == null || a.Contains("kind") || b.Contains("kind")) return true;
            return a.Any(b.Contains) || (a.Contains("parentId") && b.Any(IsTransform)) ||
                (b.Contains("parentId") && a.Any(IsTransform));
        }

        static bool IsTransform(string field) => field == "position" || field == "rotation" || field == "scale";

        static void UseLocalForOtherFields(ObjectRecord incoming, ObjectRecord local)
        {
            var fields = incoming.fields;
            if (!fields.Contains("name")) incoming.name = local.name;
            if (!fields.Contains("kind")) incoming.kind = local.kind;
            if (!fields.Contains("parentId")) incoming.parentId = local.parentId;
            if (!fields.Contains("position")) incoming.position = local.position;
            if (!fields.Contains("rotation")) incoming.rotation = local.rotation;
            if (!fields.Contains("scale")) incoming.scale = local.scale;
            if (!fields.Contains("visible")) incoming.visible = local.visible;
            if (!fields.Contains("camera")) incoming.camera = null;
            if (!fields.Contains("light")) incoming.light = null;
            if (!fields.Contains("mesh")) incoming.mesh = null;
            if (!fields.Contains("materials")) incoming.materials = null;
        }

        static void RememberRemoteChange(ObjectRecord incoming, LiveLinkObject marker)
        {
            if (importingMessage.phase == "layout" && incoming.kind == "MESH") streaming.Targets[incoming.id] = marker;
            baseline.TryGetValue(incoming.id, out var previous);
            bool sameKind = previous != null && previous.Record.kind == incoming.kind;
            bool captureGeometry = !sameKind || incoming.mesh != null || incoming.meshRef != null;
            bool captureMaterials = !sameKind || incoming.materials != null || incoming.materialRef != null;
            var current = LiveLinkCodec.CaptureObject(Root, marker, captureGeometry, captureMaterials);
            if (!captureGeometry) current.Geometry = previous.Geometry;
            if (!captureMaterials) current.Record.materials = previous.Record.materials;
            if (sameKind && incoming.fields != null)
            {
                // Keep unsent local edits outside the received mask visible to SendChanges.
                current.Record.fields = incoming.fields;
                var camera = current.Record.camera;
                var light = current.Record.light;
                UseLocalForOtherFields(current.Record, previous.Record);
                current.Record.camera = incoming.fields.Contains("camera") ? camera : previous.Record.camera;
                current.Record.light = incoming.fields.Contains("light") ? light : previous.Record.light;
                if (!captureMaterials) current.Record.materials = previous.Record.materials;
                current.Record.fields = null;
            }
            if (importingMessage.phase != "geometry" && LiveLinkCodec.IncludeScopeSelf(Root) &&
                marker.transform != LiveLinkCodec.ActiveRoot(Root) && string.IsNullOrEmpty(incoming.parentId) &&
                incoming.position != null)
            {
                current.Record.parentId = "";
                current.Record.position = incoming.position;
                current.Record.rotation = incoming.rotation;
                current.Record.scale = incoming.scale;
            }
            baseline[incoming.id] = current;
        }

        static void AdvanceImport(double now, bool deferPreview = false)
        {
            if (!import.Step()) return;
            lastRemoteActivity = now;
            nextSave = now + 2;
            if (savedPrefabToClean != null) prefabCleanupAt = EditorApplication.timeSinceStartup + PrefabCleanupDelay;
            if (importingMessage.full && IsInPrefabMode) CommitSource();
            foreach (string id in importingMessage.deleted ?? Array.Empty<string>()) baseline.Remove(id);
            received = importingMessage.sequence;
            bool endedModal = activeGestureGroup >= 0 && gestureModalActive && !importingMessage.modal;
            LiveLinkPreview.NoteRemoteChange(importingMessage);
            EndImport();
            if (endedModal) FinalizeGesture();
            HasSnapshot = streaming == null;
            hasHistory = true;
            SendAck();
            LastError = "";
            // While Blender has focus, the mirror renders without repainting Unity's SceneViews.
            if (!LiveLinkPreview.IsEnabled || EditorApplication.isFocused)
                SceneView.RepaintAll();
            if (HasSnapshot)
            {
                if (deferPreview)
                    pendingImmediatePreview = true;
                else
                {
                    LiveLinkPreview.RequestImmediateFrame();
                    RefreshPreviewAndAssets(now);
                }
            }
        }

        static void RefreshPreviewAndAssets(double now)
        {
            if (HasSnapshot && IsConnected) LiveLinkPreview.Tick(transport, session);
            if (now >= nextSave)
            {
                nextSave = now + 2;
                LiveLinkCodec.SaveAssets();
            }
        }

        static void BeginOrContinueGesture(bool modal, double now)
        {
            if (activeGestureGroup >= 0 && Undo.GetCurrentGroup() != activeGestureGroup)
                FinalizeGesture();
            if (activeGestureGroup < 0)
            {
                Undo.IncrementCurrentGroup();
                activeGestureGroup = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName("Synchroniser le prefab Blender");
                gestureRecordedUndo.Clear();
                gestureStartTransforms.Clear();
            }
            lastGestureTick = now;
            gestureModalActive |= modal;
        }

        static void RecordGestureStartTransform(Transform t)
        {
            if (t != null && !gestureStartTransforms.ContainsKey(t))
                gestureStartTransforms.Add(t, (t.localPosition, t.localRotation, t.localScale));
        }

        static void FinalizeGesture(bool forceRevert = false)
        {
            if (activeGestureGroup < 0) return;
            int group = activeGestureGroup;
            activeGestureGroup = -1;
            gestureModalActive = false;
            lastGestureTick = 0;
            if (Undo.GetCurrentGroup() == group)
            {
                if (forceRevert || AllGestureTransformsMatchStart())
                    Undo.RevertAllDownToGroup(group);
                else
                {
                    Undo.CollapseUndoOperations(group);
                    Undo.IncrementCurrentGroup();
                }
            }
            gestureRecordedUndo.Clear();
            gestureStartTransforms.Clear();
        }

        static bool AllGestureTransformsMatchStart()
        {
            foreach (var pair in gestureStartTransforms)
            {
                Transform t = pair.Key;
                if (t == null) return false;
                var start = pair.Value;
                if (Vector3.Distance(t.localPosition, start.pos) > 1e-5f ||
                    Quaternion.Angle(t.localRotation, start.rot) > 0.001f ||
                    Vector3.Distance(t.localScale, start.scale) > 1e-5f)
                    return false;
            }
            return true;
        }

        static void EndImport()
        {
            import?.Dispose();
            import = null;
            importingMessage = null;
        }

        static void PumpOutgoingStream()
        {
            if (outgoingStream == null || pending != null) return;
            if (outgoingStream.Cursor >= outgoingStream.Meshes.Count)
            {
                var complete = new SyncMessage
                {
                    session = session, sequence = sequence + 1, phase = "complete",
                    full = false, objects = Array.Empty<ObjectRecord>(), deleted = Array.Empty<string>()
                };
                pending = LiveLinkJson.Serialize(complete);
                pendingMessage = complete;
                sequence++;
                outgoingStream = null;
                transport.Send(pending);
                return;
            }
            var batch = new List<ObjectRecord>();
            long approxBytes = 0;
            while (outgoingStream.Cursor < outgoingStream.Meshes.Count && batch.Count < 128 &&
                   (batch.Count == 0 || approxBytes < 2 * 1024 * 1024))
            {
                var (state, mesh) = outgoingStream.Meshes[outgoingStream.Cursor++];
                ObjectRecord r = state.Record;
                string meshRef = string.IsNullOrEmpty(state.Geometry) ? r.id : state.Geometry;
                bool sendGeo = mesh != null && outgoingStream.KnownMeshes.Add(meshRef);
                string meshData = sendGeo && outgoingStream.BinaryMesh ? ProgressiveMesh.Encode(mesh) : null;
                var entry = new ObjectRecord
                {
                    id = r.id, name = r.name, kind = r.kind, parentId = r.parentId,
                    position = r.position, rotation = r.rotation, scale = r.scale, visible = r.visible,
                    meshRef = meshRef,
                    meshData = meshData,
                    mesh = sendGeo && meshData == null ? mesh : null,
                    materials = r.materials
                };
                approxBytes += (meshData?.Length ?? 0) + 512;
                batch.Add(entry);
            }
            var msg = new SyncMessage
            {
                session = session, sequence = sequence + 1, phase = "geometry",
                full = false, objects = batch.ToArray(), deleted = Array.Empty<string>()
            };
            string serialized = LiveLinkJson.Serialize(msg);
            if (System.Text.Encoding.UTF8.GetByteCount(serialized) + 1 > LocalTransport.MaxFrameBytes)
            {
                outgoingStream = null;
                Suspend("Un lot de géométrie Unity dépasse 64 Mio : réduire le maillage.", send: true);
                return;
            }
            pending = serialized;
            pendingMessage = msg;
            sequence++;
            transport.Send(pending);
        }

        static void SendChanges()
        {
            var fresh = LiveLinkCodec.Capture(Root, preferredMarker: id => baseline.TryGetValue(id, out var state) ? state.Marker : null);
            var changed = new List<ObjectRecord>();
            foreach (var pair in fresh)
            {
                RecordState state = pair.Value;
                baseline.TryGetValue(pair.Key, out var previous);
                bool geometryChanged = previous == null || previous.Geometry != state.Geometry;
                bool materialsChanged = previous == null || !state.HasSameMaterials(previous);
                if (previous != null && !geometryChanged && !materialsChanged && state.HasSameMetadata(previous)) continue;
                // Payload omission is intentional: transform edits preserve Blender modifiers/material nodes.
                ObjectRecord record = state.Record;
                string meshData = geometryChanged && peerBinaryMesh && record.mesh != null
                    ? ProgressiveMesh.Encode(record.mesh) : null;
                changed.Add(new ObjectRecord
                {
                    id = record.id, name = record.name, kind = record.kind, parentId = record.parentId,
                    position = record.position, rotation = record.rotation, scale = record.scale, visible = record.visible,
                    light = record.light, camera = record.camera,
                    fields = state.ChangedFields(previous, geometryChanged, materialsChanged),
                    meshData = meshData,
                    mesh = geometryChanged && meshData == null ? record.mesh : null,
                    materials = materialsChanged ? record.materials : null
                });
            }
            string[] deleted = baseline.Keys.Where(id => !fresh.ContainsKey(id)).ToArray();
            if (changed.Count > 0 || deleted.Length > 0)
            {
                var message = new SyncMessage { session = session, sequence = sequence + 1, objects = changed.ToArray(), deleted = deleted };
                string serialized = LiveLinkJson.Serialize(message);
                if (System.Text.Encoding.UTF8.GetByteCount(serialized) + 1 > LocalTransport.MaxFrameBytes)
                {
                    Suspend("Les modifications Unity dépassent la limite de 64 Mio par message : cibler un groupe plus petit.", send: true);
                    return;
                }
                pending = serialized;
                pendingMessage = message;
                sequence++;
                transport.Send(pending);
            }
            baseline = fresh;
        }
    }
}