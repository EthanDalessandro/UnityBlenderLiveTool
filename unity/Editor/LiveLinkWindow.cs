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
        string actionError;
        string actionNotice;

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
                    if (GUILayout.Button("Lier ce Prefab à Blender"))
                    {
                        try { LiveLinkService.LinkCurrentPrefab(); actionError = ""; actionNotice = ""; }
                        catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                    }
                }
                if (LiveLinkService.CanPushPendingPrefab)
                {
                    if (GUILayout.Button("Lier et envoyer ce Prefab → Blender") &&
                        ConfirmPushMode("Envoyer ce Prefab vers Blender", out bool replaceBlender))
                    {
                        try
                        {
                            int enabled = LiveLinkService.LinkCurrentPrefab(pushToBlender: true, replaceBlender: replaceBlender);
                            actionError = "";
                            actionNotice = enabled > 0 ? $"Prefab lié · Read/Write activé automatiquement sur {enabled} modèle(s)." : "";
                        }
                        catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                    }
                }
                EditorGUILayout.HelpBox(problem ?? "Cliquer ci-dessus pour lier ce prefab à Blender et l'éditer en direct.",
                    problem != null ? MessageType.Warning : MessageType.Info);
            }
            else
            {
                bool running = LiveLinkService.IsRunning;
                bool retrying = LiveLinkService.IsRetryingListen;
                using (new EditorGUI.DisabledScope(running))
                {
                    port = EditorGUILayout.IntField("Port local", port);
                    interval = EditorGUILayout.Slider("Intervalle (secondes)", interval, .05f, 2f);
                }
                if (!running)
                {
                    using (new EditorGUI.DisabledScope(port < 1024 || port > 65535))
                        if (GUILayout.Button(retrying ? "Réessayer sur ce port" : "Reprendre le lien")) LiveLinkService.Start(port, interval);
                }
                if (running || retrying)
                {
                    if (GUILayout.Button("Mettre le lien en pause")) LiveLinkService.Stop();
                }
                string state = !LiveLinkService.IsRunning
                    ? (LiveLinkService.IsRetryingListen ? "Écoute indisponible · réessai automatique"
                        : LiveLinkService.IsSceneAutoConnectSuppressed ? "En pause (scène non liée)" : "En pause")
                    : LiveLinkService.CanReplaceLink ? "Liaison suspendue"
                    : LiveLinkService.IsPendingPushFromUnity ? (!LiveLinkService.IsConnected ? "Envoi Unity → Blender en attente de Blender…" : "Envoi Unity → Blender…")
                    : LiveLinkService.IsStreaming ? "Import progressif…" : LiveLinkService.IsImporting ? "Import dans la scène Unity…" : !LiveLinkService.IsConnected ? "En attente de Blender…"
                    : !LiveLinkService.HasSnapshot ? "Réception de la scène initiale…" : LiveLinkService.IsSending ? "Synchronisation…" : "Synchronisé";
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("État", state);
                if (!string.IsNullOrEmpty(LiveLinkService.PeerName)) EditorGUILayout.LabelField("Scène Blender", LiveLinkService.PeerName);
                LiveLinkPreview.SelectedCamera = (Camera)EditorGUILayout.ObjectField(
                    new GUIContent(
                        LiveLinkPreview.SelectedCamera == null ? "Caméra d’aperçu (vue Scene)" : "Caméra d’aperçu (verrouillée)",
                        "Vide : suit la vue Scene Unity (y compris en Mode Prefab). Renseignée : verrouille l’aperçu sur cette caméra."),
                    LiveLinkPreview.SelectedCamera, typeof(Camera), true);
                if (inPrefab && LiveLinkPreview.SelectedCamera != null &&
                    !PrefabStageUtility.GetCurrentPrefabStage().IsPartOfPrefabContents(LiveLinkPreview.SelectedCamera.gameObject))
                    EditorGUILayout.HelpBox("La caméra est hors du prefab. L'aperçu suit la vue Scene du prefab.", MessageType.Info);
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
                EditorGUILayout.LabelField("Objets liés", LiveLinkService.LinkedCount.ToString());
                EditorGUILayout.ObjectField("Racine liée", LiveLinkService.Root, typeof(LiveLinkRoot), true);
                using (new EditorGUI.DisabledScope(LiveLinkService.IsBusy))
                {
                    EditorGUILayout.BeginHorizontal();
                    Transform currentScope = LiveLinkService.SyncScope;
                    Transform chosenScope = (Transform)EditorGUILayout.ObjectField(
                        new GUIContent("Groupe cible",
                            "Vide : synchronise toute la racine liée. Renseigné : synchronise uniquement les enfants de ce groupe."),
                        currentScope, typeof(Transform), true);
                    if (chosenScope != currentScope)
                    {
                        try { LiveLinkService.SetSyncScope(chosenScope); actionError = ""; actionNotice = ""; }
                        catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                    }
                    using (new EditorGUI.DisabledScope(Selection.activeTransform == null))
                    {
                        if (GUILayout.Button("Sélection", GUILayout.Width(68)))
                        {
                            try { LiveLinkService.SetSyncScope(Selection.activeTransform); actionError = ""; actionNotice = ""; }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        }
                    }
                    using (new EditorGUI.DisabledScope(currentScope == null))
                    {
                        if (GUILayout.Button("Tout", GUILayout.Width(42)))
                        {
                            try { LiveLinkService.SetSyncScope(null); actionError = ""; actionNotice = ""; }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        }
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (LiveLinkService.CanImportFromBlender || LiveLinkService.CanPushToBlender)
                {
                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("Sens d’intégration", EditorStyles.boldLabel);
                    EditorGUILayout.BeginHorizontal();
                    using (new EditorGUI.DisabledScope(!LiveLinkService.CanImportFromBlender))
                    {
                        if (GUILayout.Button("Importer Blender → Unity") &&
                            EditorUtility.DisplayDialog("Importer Blender → Unity",
                                "Le contenu du groupe cible Unity sera remplacé par le périmètre ouvert dans Blender. Les changements Unity en attente seront perdus.",
                                "Importer Blender → Unity", "Annuler"))
                        {
                            try { LiveLinkService.ReplaceLinkFromBlender(); actionError = ""; actionNotice = ""; }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        }
                    }
                    using (new EditorGUI.DisabledScope(!LiveLinkService.CanPushToBlender))
                    {
                        if (GUILayout.Button("Envoyer Unity → Blender") &&
                            ConfirmPushMode("Envoyer Unity → Blender", out bool replaceBlender))
                        {
                            try
                            {
                                int enabled = LiveLinkService.PushLinkToBlender(replaceBlender: replaceBlender);
                                actionError = "";
                                actionNotice = enabled > 0
                                    ? $"Envoi Unity → Blender lancé · Read/Write activé automatiquement sur {enabled} modèle(s)."
                                    : "";
                            }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        }
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (inPrefab)
                {
                    EditorGUILayout.HelpBox("Mode Prefab actif : les modifications Blender mettent à jour ce prefab en direct. Enregistrer le prefab (Ctrl+S) pour propager aux instances.", MessageType.None);
                    using (new EditorGUI.DisabledScope(LiveLinkService.IsBusy))
                    {
                        if (GUILayout.Button("Délier ce Prefab"))
                        {
                            try { if (LiveLinkService.ConfirmAndUnlinkCurrentPrefab()) { actionError = ""; actionNotice = ""; } }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        }
                    }
                }
                else
                {
                    using (new EditorGUI.DisabledScope(!LiveLinkService.HasSnapshot || LiveLinkService.IsImporting))
                    {
                        if (GUILayout.Button("Lier la sélection Unity à Blender"))
                        {
                            try
                            {
                                int enabled = LiveLinkService.AdoptSelection();
                                actionError = "";
                                actionNotice = enabled > 0 ? $"Sélection liée à Blender (Read/Write activé automatiquement sur {enabled} modèle(s))." : "";
                            }
                            catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                        }
                    }
                    EditorGUILayout.HelpBox("Seuls les descendants du groupe cible (ou de la racine liée) sont synchronisés. Créer un objet dessous ou lier la sélection pour l'envoyer à Blender.", MessageType.None);
                }
            }
            using (new EditorGUI.DisabledScope(LiveLinkService.IsBusy))
            {
                if (GUILayout.Button("Nettoyer les données inutilisées"))
                {
                    try { actionNotice = LiveLinkAssetStore.RunInteractiveCleanup(); actionError = ""; }
                    catch (Exception ex) { actionError = ex.Message; actionNotice = ""; }
                }
            }
            if (!string.IsNullOrEmpty(LiveLinkService.LastError)) EditorGUILayout.HelpBox(LiveLinkService.LastError, MessageType.Error);
            if (!string.IsNullOrEmpty(actionError)) EditorGUILayout.HelpBox(actionError, MessageType.Error);
            if (!string.IsNullOrEmpty(actionNotice)) EditorGUILayout.HelpBox(actionNotice, MessageType.Info);
        }
    }
}
