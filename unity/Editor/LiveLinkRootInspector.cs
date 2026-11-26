using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BlenderUnityLive.Editor
{
    [CustomEditor(typeof(LiveLinkRoot))]
    internal sealed class LiveLinkRootInspector : UnityEditor.Editor
    {
        string error;

        public override void OnInspectorGUI()
        {
            var root = (LiveLinkRoot)target;
            if (PrefabStageUtility.GetPrefabStage(root.gameObject) != null)
            {
                EditorGUILayout.HelpBox("Ce prefab est lié en direct à Blender Unity Live. Enregistrer le prefab (Ctrl+S) pour propager aux instances.", MessageType.Info);
                if (GUILayout.Button("Ouvrir Blender Unity Live")) LiveLinkWindow.Open();
                using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling ||
                    LiveLinkService.IsImporting || LiveLinkService.IsStreaming))
                {
                    if (GUILayout.Button("Délier ce Prefab") &&
                        EditorUtility.DisplayDialog("Délier ce Prefab", "Les marqueurs Blender Unity Live seront retirés de ce prefab. Les maillages, matériaux et le GUID du prefab restent intacts.", "Délier", "Annuler"))
                    {
                        try
                        {
                            error = null;
                            LiveLinkService.UnlinkCurrentPrefab();
                            GUIUtility.ExitGUI();
                        }
                        catch (Exception ex)
                        {
                            error = ex.Message;
                            Debug.LogException(ex, root);
                        }
                    }
                }
                if (error != null) EditorGUILayout.HelpBox(error, MessageType.Error);
                return;
            }
            if (EditorUtility.IsPersistent(root) || PrefabUtility.IsPartOfPrefabInstance(root))
            {
                EditorGUILayout.HelpBox("Ce prefab est configuré pour Blender Unity Live. Ouvrir le prefab en mode édition pour le synchroniser avec Blender.", MessageType.Info);
                return;
            }

            string unavailable = LiveLinkPrefabCopy.CannotCopy(root);
            using (new EditorGUI.DisabledScope(unavailable != null))
            {
                if (GUILayout.Button("Créer une copie pour prefab"))
                {
                    try
                    {
                        error = null;
                        Selection.activeGameObject = LiveLinkPrefabCopy.Create(root);
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                        Debug.LogException(ex, root);
                    }
                }
            }
            if (unavailable != null) EditorGUILayout.HelpBox(unavailable, MessageType.Info);
            if (error != null) EditorGUILayout.HelpBox(error, MessageType.Error);
        }

        public override bool RequiresConstantRepaint() => LiveLinkService.IsImporting || LiveLinkService.IsStreaming;
    }
}
