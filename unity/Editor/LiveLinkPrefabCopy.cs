using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BlenderUnityLive.Editor
{
    internal static class LiveLinkPrefabCopy
    {
        const string ExportFolder = "Assets/BlenderUnityLiveExports";

        internal static string CannotCopy(LiveLinkRoot source)
        {
            if (source == null || EditorUtility.IsPersistent(source) || !source.gameObject.scene.isLoaded ||
                PrefabStageUtility.GetPrefabStage(source.gameObject) != null)
                return "Sélectionner la racine Blender Unity Live dans la scène.";
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return "Quitter le mode Play pour créer la copie.";
            if ((LiveLinkService.IsImporting || LiveLinkService.IsStreaming) && LiveLinkService.Root == source)
                return "Attendre la fin de l’import avant de créer la copie.";
            if (source.transform.childCount == 0)
                return source.syncScope != null && !source.syncScope.IsChildOf(source.transform)
                    ? "Le groupe cible est hors de la racine : créer un prefab directement depuis ce groupe."
                    : "La racine ne contient encore aucun objet à copier.";
            return null;
        }

        internal static GameObject Create(LiveLinkRoot source)
        {
            string reason = CannotCopy(source);
            if (reason != null) throw new InvalidOperationException(reason);

            GameObject copy = null;
            string assetPath = null;
            var resources = new Dictionary<Object, Object>();
            try
            {
                // Clone the whole hierarchy in one call so references between children follow the copy.
                copy = Object.Instantiate(source.gameObject);
                SceneManager.MoveGameObjectToScene(copy, source.gameObject.scene);
                copy.name = GameObjectUtility.GetUniqueNameForSibling(null, source.name + " - Copie prefab");

                foreach (var marker in copy.GetComponentsInChildren<LiveLinkGenerated>(true))
                {
                    marker.gameObject.hideFlags &= ~HideFlags.HideInHierarchy;
                    Object.DestroyImmediate(marker);
                }
                foreach (var marker in copy.GetComponentsInChildren<LiveLinkObject>(true)) Object.DestroyImmediate(marker);
                foreach (var marker in copy.GetComponentsInChildren<LiveLinkRoot>(true)) Object.DestroyImmediate(marker);

                foreach (var filter in copy.GetComponentsInChildren<MeshFilter>(true))
                    filter.sharedMesh = SnapshotResource(filter.sharedMesh, resources);
                foreach (var collider in copy.GetComponentsInChildren<MeshCollider>(true))
                    collider.sharedMesh = SnapshotResource(collider.sharedMesh, resources);
                foreach (var skin in copy.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    skin.sharedMesh = SnapshotResource(skin.sharedMesh, resources);
                foreach (var renderer in copy.GetComponentsInChildren<Renderer>(true))
                {
                    var materials = renderer.sharedMaterials;
                    for (int i = 0; i < materials.Length; i++)
                        materials[i] = SnapshotResource(materials[i], resources);
                    renderer.sharedMaterials = materials;
                }

                if (resources.Count > 0)
                {
                    if (!AssetDatabase.IsValidFolder(ExportFolder)) AssetDatabase.CreateFolder("Assets", "BlenderUnityLiveExports");
                    string safeName = string.Join("_", copy.name.Split(Path.GetInvalidFileNameChars())).TrimEnd(' ', '.');
                    if (string.IsNullOrEmpty(safeName)) safeName = "LiveLinkCopy";
                    assetPath = AssetDatabase.GenerateUniqueAssetPath(ExportFolder + "/" + safeName + ".asset");
                    using (var batch = new AssetDatabase.AssetEditingScope())
                    {
                        bool first = true;
                        foreach (Object resource in resources.Values)
                        {
                            if (first)
                            {
                                resource.name = Path.GetFileNameWithoutExtension(assetPath);
                                AssetDatabase.CreateAsset(resource, assetPath);
                                first = false;
                            }
                            else AssetDatabase.AddObjectToAsset(resource, assetPath);
                        }
                    }
                    AssetDatabase.SaveAssetIfDirty(AssetDatabase.GUIDFromAssetPath(assetPath));
                }

                Undo.RegisterCreatedObjectUndo(copy, "Créer une copie pour prefab");
                EditorSceneManager.MarkSceneDirty(copy.scene);
                return copy;
            }
            catch
            {
                if (copy != null) Object.DestroyImmediate(copy);
                if (assetPath != null) AssetDatabase.DeleteAsset(assetPath);
                foreach (Object resource in resources.Values)
                    if (resource != null && !EditorUtility.IsPersistent(resource)) Object.DestroyImmediate(resource);
                throw;
            }
        }

        static T SnapshotResource<T>(T source, Dictionary<Object, Object> resources) where T : Object
        {
            if (source == null) return null;
            string path = AssetDatabase.GetAssetPath(source);
            if (EditorUtility.IsPersistent(source) && !path.StartsWith(LiveLinkCodec.DataFolder + "/", StringComparison.OrdinalIgnoreCase))
                return source;
            if (resources.TryGetValue(source, out Object existing)) return (T)existing;
            T copy = Object.Instantiate(source);
            copy.name = source.name;
            copy.hideFlags = HideFlags.None;
            resources.Add(source, copy);
            return copy;
        }
    }
}
