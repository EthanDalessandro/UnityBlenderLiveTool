using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BlenderUnityLive.Editor
{
    public sealed class LiveLinkWindow : EditorWindow
    {
        int port = 9876;
        float interval = .1f;
        bool showNetworkSettings;
        string actionError;
        string actionNotice;
        int cachedScopeCount;
        double nextScopeCountAt;

        [MenuItem("Tools/Blender Unity Live")]
        public static void Open() => GetWindow<LiveLinkWindow>("Blender Unity Live");

        void OnEnable()
        {
            minSize = new Vector2(370, 420);
            port = LiveLinkService.Port;
            interval = LiveLinkService.Interval;
            EditorApplication.update += Refresh;
            PrefabStage.prefabStageOpened += OnPrefabStageChanged;
            PrefabStage.prefabStageClosing += OnPrefabStageChanged;
        }
        void OnDisable()
        {
            EditorApplication.update -= Refresh;
            PrefabStage.prefabStageOpened -= OnPrefabStageChanged;
            PrefabStage.prefabStageClosing -= OnPrefabStageChanged;
        }
        void OnPrefabStageChanged(PrefabStage _)
        {
            actionError = "";
            actionNotice = "";
            nextScopeCountAt = 0;
            EditorApplication.delayCall += Repaint;
        }
        double nextRepaint;
        void Refresh()
        {
            if ((!LiveLinkService.IsRunning && !LiveLinkService.IsRetryingListen) || EditorApplication.timeSinceStartup < nextRepaint) return;
            nextRepaint = EditorApplication.timeSinceStartup + .2;
            Repaint();
        }

        static bool ConfirmPushMode(string title, out bool replaceBlender)
        {
            int choice = EditorUtility.DisplayDialogComplex(
                title,
                "Comment intégrer les objets Unity dans le périmètre ouvert de Blender ?\n\n" +
                "• Ajouter : conserve les objets déjà présents dans Blender et ajoute ceux d'Unity sans les renvoyer vers Unity.\n" +
                "• Écraser : remplace tout le périmètre synchronisé de Blender par Unity.\n\n" +
                "Read/Write Enabled sera activé automatiquement sur les modèles Unity non lisibles.",
                "Ajouter (conserver Blender)",
                "Annuler",
                "Écraser Blender");
            if (choice == 1)
            {
                replaceBlender = true;
                return false;
            }
            replaceBlender = choice == 2;
            return true;
        }

        static bool ConfirmImportFromBlender()
        {
            int count = LiveLinkService.ScopeObjectCount;
            if (count == 0) return true;
            return EditorUtility.DisplayDialog(
                "Importer Blender → Unity",
                $"Le contenu actuel du périmètre Unity ({count} objet(s)) sera remplacé par le périmètre ouvert dans Blender.",
                "Importer Blender → Unity",
                "Annuler");
        }

        static string FormatStateLabel()
        {
            if (!LiveLinkService.IsRunning)
                return LiveLinkService.IsRetryingListen ? "Écoute indisponible · réessai automatique"
                    : LiveLinkService.IsSceneAutoConnectSuppressed ? "En pause (scène non liée)" : "En pause";
            if (LiveLinkService.IsAwaitingDirection) return "Connecté · Choisir un sens ci-dessous";
            if (LiveLinkService.CanImportFromBlender && !LiveLinkService.HasSnapshot) return "Liaison suspendue";
            if (LiveLinkService.IsPendingPushFromUnity)
                return !LiveLinkService.IsConnected ? "Envoi Unity → Blender en attente de Blender…" : "Envoi Unity → Blender…";
            if (LiveLinkService.IsStreaming) return "Import progressif…";
            if (LiveLinkService.IsImporting) return "Import dans la scène Unity…";
            if (!LiveLinkService.IsConnected) return "En attente de Blender…";
            if (!LiveLinkService.HasSnapshot) return "Connexion en cours…";
            return LiveLinkService.IsSending
                ? $"Synchronisation… ({LiveLinkService.LinkedCount} objet(s))"
                : $"Synchronisé en direct · {LiveLinkService.LinkedCount} objet(s)";
        }

        void RunAction(Action action)
        {
            try { action(); actionError = ""; actionNotice = ""; }
            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
        }

        void OnGUI()
        {
            EditorGUILayout.LabelField("Blender ↔ Unity", EditorStyles.boldLabel);
            bool inPrefab = LiveLinkService.IsInPrefabMode;
            bool prefabLinked = inPrefab && LiveLinkService.IsPrefabLinked;
            if (inPrefab) EditorGUILayout.LabelField("Cible", $"Prefab « {LiveLinkService.CurrentPrefabName} »");

            if (inPrefab && !prefabLinked)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("État", "Prefab non lié");
                string problem = LiveLinkService.PrefabLinkProblem;
                using (new EditorGUI.DisabledScope(LiveLinkService.IsBusy || problem != null))
                {
                    if (GUILayout.Button("Lier ce Prefab à Blender", GUILayout.Height(26)))
                        RunAction(() => LiveLinkService.LinkCurrentPrefab());
                }
                EditorGUILayout.HelpBox(
                    problem ?? "Lie ce prefab à Blender sans rien importer ni écraser tant que vous n'avez pas choisi le sens.",
                    problem != null ? MessageType.Warning : MessageType.Info);
            }
            else
            {
                bool running = LiveLinkService.IsRunning;
                bool retrying = LiveLinkService.IsRetryingListen;
                EditorGUILayout.LabelField("État", FormatStateLabel());
                if (!string.IsNullOrEmpty(LiveLinkService.PeerName))
                    EditorGUILayout.LabelField("Scène Blender", LiveLinkService.PeerName);

                EditorGUILayout.BeginHorizontal();
                if (!running)
                {
                    using (new EditorGUI.DisabledScope(port < 1024 || port > 65535))
                        if (GUILayout.Button(retrying ? "Réessayer sur ce port" : "Connecter / Reprendre"))
                            LiveLinkService.Start(port, interval);
                }
                if (running || retrying)
                {
                    if (GUILayout.Button("Mettre le lien en pause")) LiveLinkService.Stop();
                }
                EditorGUILayout.EndHorizontal();

                showNetworkSettings = EditorGUILayout.Foldout(showNetworkSettings, "Réglages réseau (port / fréquence)", true);
                if (showNetworkSettings)
                {
                    using (new EditorGUI.DisabledScope(running))
                    {
                        port = EditorGUILayout.IntField("Port local", port);
                        interval = EditorGUILayout.Slider("Intervalle (secondes)", interval, .05f, 2f);
                    }
                }

                if (LiveLinkService.IsImporting)
                {
                    int total = LiveLinkService.ImportTotal;
                    int done = LiveLinkService.ImportedCount;
                    EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(), total > 0 ? (float)done / total : 0, $"{done} / {total} objets traités");
                }
                if (LiveLinkService.IsStreaming && LiveLinkService.MeshTotal > 0)
                {
                    int total = LiveLinkService.MeshTotal;
                    int done = LiveLinkService.MeshesImported;
                    EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(), (float)done / total, $"{done} / {total} maillages");
                }
                if (LiveLinkService.IsAwaitingDirection)
                {
                    EditorGUILayout.HelpBox(
                        "Blender et Unity sont connectés. Vérifiez votre cible ci-dessous puis choisissez le sens d'intégration.",
                        MessageType.Info);
                }

                EditorGUILayout.Space();
                EditorGUILayout.LabelField("1. Cible Unity (quoi synchroniser)", EditorStyles.boldLabel);
                using (new EditorGUI.DisabledScope(LiveLinkService.IsBusy))
                {
                    EditorGUILayout.BeginHorizontal();
                    Transform currentScope = LiveLinkService.SyncScope;
                    Transform chosenScope = (Transform)EditorGUILayout.ObjectField(
                        new GUIContent("Cible",
                            "Vide : synchronise toute la racine liée. Objet 3D : synchronise l'objet (et ses enfants). Groupe vide : synchronise ses enfants."),
                        currentScope, typeof(Transform), true);
                    if (chosenScope != currentScope)
                    {
                        RunAction(() => LiveLinkService.SetSyncScope(chosenScope));
                        nextScopeCountAt = 0;
                    }
                    using (new EditorGUI.DisabledScope(Selection.activeTransform == null))
                    {
                        if (GUILayout.Button("Prendre sélection", GUILayout.Width(112)))
                        {
                            RunAction(() => LiveLinkService.SetSyncScope(Selection.activeTransform));
                            nextScopeCountAt = 0;
                        }
                    }
                    using (new EditorGUI.DisabledScope(currentScope == null))
                    {
                        if (GUILayout.Button("Tout", GUILayout.Width(42)))
                        {
                            RunAction(() => LiveLinkService.SetSyncScope(null));
                            nextScopeCountAt = 0;
                        }
                    }
                    EditorGUILayout.EndHorizontal();

                    if (Event.current.type == EventType.Layout && EditorApplication.timeSinceStartup >= nextScopeCountAt)
                    {
                        cachedScopeCount = LiveLinkService.ScopeObjectCount;
                        nextScopeCountAt = EditorApplication.timeSinceStartup + 0.5;
                    }
                    int scopeCount = cachedScopeCount;
                    string scopeSummary = currentScope == null
                        ? $"Périmètre : toute la racine liée ({scopeCount} objet(s))"
                        : LiveLinkService.IsScopeSingleObject
                            ? $"Périmètre : objet « {currentScope.name} » et ses enfants ({scopeCount} objet(s))"
                            : $"Périmètre : enfants du groupe « {currentScope.name} » ({scopeCount} objet(s))";
                    EditorGUILayout.LabelField(scopeSummary, EditorStyles.miniLabel);
                }

                EditorGUILayout.Space();
                EditorGUILayout.LabelField("2. Sens d’intégration (quand et dans quel sens)", EditorStyles.boldLabel);
                EditorGUILayout.BeginHorizontal();
                using (new EditorGUI.DisabledScope(!LiveLinkService.CanImportFromBlender))
                {
                    if (GUILayout.Button("Importer Blender → Unity", GUILayout.Height(28)) && ConfirmImportFromBlender())
                        RunAction(() => LiveLinkService.ReplaceLinkFromBlender());
                }
                using (new EditorGUI.DisabledScope(!LiveLinkService.CanPushToBlender))
                {
                    if (GUILayout.Button("Envoyer Unity → Blender", GUILayout.Height(28)) &&
                        ConfirmPushMode("Envoyer Unity → Blender", out bool replaceBlender))
                    {
                        EditorApplication.delayCall += () =>
                        {
                            if (this == null) return;
                            try
                            {
                                int enabled = LiveLinkService.PushLinkToBlender(replaceBlender: replaceBlender);
                                actionError = "";
                                actionNotice = enabled > 0
                                    ? $"Envoi Unity → Blender lancé · Read/Write activé automatiquement sur {enabled} modèle(s)."
                                    : "";
                            }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                            nextScopeCountAt = 0;
                            Repaint();
                        };
                    }
                }
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.Space();
                EditorGUILayout.LabelField("3. Aperçu & Outils", EditorStyles.boldLabel);
                LiveLinkPreview.SelectedCamera = (Camera)EditorGUILayout.ObjectField(
                    new GUIContent(
                        LiveLinkPreview.SelectedCamera == null ? "Caméra d’aperçu (vue Scene)" : "Caméra d’aperçu (verrouillée)",
                        "Vide : suit la vue Scene Unity (y compris en Mode Prefab). Renseignée : verrouille l’aperçu sur cette caméra."),
                    LiveLinkPreview.SelectedCamera, typeof(Camera), true);
                if (inPrefab && LiveLinkPreview.SelectedCamera != null &&
                    !PrefabStageUtility.GetCurrentPrefabStage().IsPartOfPrefabContents(LiveLinkPreview.SelectedCamera.gameObject))
                    EditorGUILayout.HelpBox("La caméra est hors du prefab. L'aperçu suit la vue Scene du prefab.", MessageType.Info);
                if (EditorPrefs.GetInt("InteractionMode", 0) != 1)
                {
                    EditorGUILayout.HelpBox(
                        "Unity limite sa fréquence en arrière-plan (Interaction Mode != No Throttling), ce qui ajoute ~100 ms de délai quand Blender est actif.",
                        MessageType.Warning);
                    if (GUILayout.Button("Activer No Throttling dans Unity"))
                    {
                        EditorPrefs.SetInt("InteractionMode", 1);
                        EditorPrefs.SetInt("ApplicationIdleTime", 0);
                        actionNotice = "Interaction Mode réglé sur No Throttling (rouvrir/fermer Preferences si besoin).";
                        actionError = "";
                    }
                }

                if (inPrefab)
                {
                    EditorGUILayout.HelpBox("Mode Prefab actif : après l'envoi initial, les modifications mettent à jour le prefab en direct. Ctrl+S pour enregistrer.", MessageType.None);
                    using (new EditorGUI.DisabledScope(LiveLinkService.IsBusy))
                    {
                        if (GUILayout.Button("Délier ce Prefab"))
                        {
                            try { if (LiveLinkService.ConfirmAndUnlinkCurrentPrefab()) { actionError = ""; actionNotice = ""; } }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        }
                    }
                }
                else if (LiveLinkService.HasSnapshot && !LiveLinkService.IsImporting)
                {
                    if (GUILayout.Button("Ajouter la sélection Unity au lien"))
                    {
                        EditorApplication.delayCall += () =>
                        {
                            if (this == null) return;
                            try
                            {
                                int enabled = LiveLinkService.AdoptSelection();
                                actionError = "";
                                actionNotice = enabled > 0 ? $"Sélection ajoutée au lien (Read/Write activé automatiquement sur {enabled} modèle(s))." : "";
                            }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                            nextScopeCountAt = 0;
                            Repaint();
                        };
                    }
                }
            }

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(true))
                EditorGUILayout.ObjectField("Racine liée", LiveLinkService.Root, typeof(LiveLinkRoot), true);
            using (new EditorGUI.DisabledScope(LiveLinkService.IsBusy))
            {
                if (GUILayout.Button("Nettoyer les données inutilisées"))
                {
                    EditorApplication.delayCall += () =>
                    {
                        if (this == null) return;
                        try { actionNotice = LiveLinkAssetStore.RunInteractiveCleanup(); actionError = ""; }
                        catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        Repaint();
                    };
                }
            }
            if (!string.IsNullOrEmpty(LiveLinkService.LastError)) EditorGUILayout.HelpBox(LiveLinkService.LastError, MessageType.Error);
            if (!string.IsNullOrEmpty(actionError)) EditorGUILayout.HelpBox(actionError, MessageType.Error);
            if (!string.IsNullOrEmpty(actionNotice)) EditorGUILayout.HelpBox(actionNotice, MessageType.Info);
        }
    }
}
