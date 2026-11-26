using System;
using UnityEditor;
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
