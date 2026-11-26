using System;
using UnityEditor;
using UnityEngine;

namespace BlenderUnityLive.Editor
{
    public sealed class LiveLinkWindow : EditorWindow
    {
        int port = 9876;
        float interval = .1f;
        string actionError;

        [MenuItem("Tools/Blender Unity Live")]
        public static void Open() => GetWindow<LiveLinkWindow>("Blender Unity Live");

        void OnEnable()
        {
            minSize = new Vector2(370, 420);
            port = LiveLinkService.Port;
            interval = LiveLinkService.Interval;
            EditorApplication.update += Refresh;
        }
        void OnDisable() { EditorApplication.update -= Refresh; }
        double nextRepaint;
        void Refresh()
        {
            if (!LiveLinkService.IsRunning || EditorApplication.timeSinceStartup < nextRepaint) return;
            nextRepaint = EditorApplication.timeSinceStartup + .2;
            Repaint();
        }

        void OnGUI()
        {
            EditorGUILayout.LabelField("Blender ↔ Unity", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(LiveLinkService.IsRunning))
            {
                port = EditorGUILayout.IntField("Port local", port);
                interval = EditorGUILayout.Slider("Intervalle (secondes)", interval, .05f, 2f);
            }
            if (LiveLinkService.IsRunning)
            {
                if (GUILayout.Button("Mettre le lien en pause")) LiveLinkService.Stop();
            }
            else if (GUILayout.Button("Reprendre le lien")) LiveLinkService.Start(port, interval);
            string state = !LiveLinkService.IsRunning ? "En pause" : LiveLinkService.CanReplaceLink ? "Liaison suspendue"
                : LiveLinkService.IsStreaming ? "Import progressif…" : LiveLinkService.IsImporting ? "Import dans la scène Unity…" : !LiveLinkService.IsConnected ? "En attente de Blender…"
                : !LiveLinkService.HasSnapshot ? "Réception de la scène initiale…" : LiveLinkService.IsSending ? "Synchronisation…" : "Synchronisé";
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("État", state);
            if (!string.IsNullOrEmpty(LiveLinkService.PeerName)) EditorGUILayout.LabelField("Scène Blender", LiveLinkService.PeerName);
            LiveLinkPreview.SelectedCamera = (Camera)EditorGUILayout.ObjectField(
                "Caméra d’aperçu", LiveLinkPreview.SelectedCamera, typeof(Camera), true);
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
            using (new EditorGUI.DisabledScope(!LiveLinkService.HasSnapshot || LiveLinkService.IsImporting))
            {
                if (GUILayout.Button("Lier la sélection Unity à Blender"))
                {
                    try { LiveLinkService.AdoptSelection(); actionError = ""; }
                    catch (Exception ex) { actionError = ex.Message; }
                }
            }
            EditorGUILayout.HelpBox("Seuls les descendants de la racine liée sont synchronisés. Créer un objet sous cette racine ou lier la sélection pour l'envoyer à Blender.", MessageType.None);
            if (LiveLinkService.CanReplaceLink && GUILayout.Button("Repartir de la scène Blender ouverte") &&
                EditorUtility.DisplayDialog("Repartir de Blender", "Le contenu de la racine liée sera remplacé par la scène Blender ouverte. Les changements Unity en attente sur cette racine seront perdus.", "Remplacer la racine liée", "Annuler"))
                LiveLinkService.ReplaceLinkFromBlender();
            if (!string.IsNullOrEmpty(LiveLinkService.LastError)) EditorGUILayout.HelpBox(LiveLinkService.LastError, MessageType.Error);
            if (!string.IsNullOrEmpty(actionError)) EditorGUILayout.HelpBox(actionError, MessageType.Error);
        }
    }
}
