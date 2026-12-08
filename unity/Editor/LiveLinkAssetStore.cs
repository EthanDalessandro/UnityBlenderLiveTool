using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BlenderUnityLive.Editor
{
    [InitializeOnLoad]
    internal static class LiveLinkAssetStore
    {
        static readonly string[] DependencyExtensions =
        {
            ".unity", ".prefab", ".asset", ".mat", ".playable", ".controller", ".overrideController",
            ".anim", ".preset", ".terrainlayer", ".guiskin", ".renderTexture", ".lighting", ".mask", ".mixer"
        };

        static readonly HashSet<string> ReferenceExtensions = new HashSet<string>(DependencyExtensions, StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, ContainerHandle> Handles = new Dictionary<string, ContainerHandle>(StringComparer.Ordinal);
        const string ExportFolder = "Assets/BlenderUnityLiveExports";
        static Dictionary<string, Material> projectMaterials;

        internal sealed class ContainerHandle
        {
            internal string LinkId;
            internal string AssetPath;
            internal LiveLinkAssetContainer MainAsset;
            internal readonly Dictionary<string, Mesh> Meshes = new Dictionary<string, Mesh>(StringComparer.Ordinal);
            internal readonly Dictionary<string, Material> Materials = new Dictionary<string, Material>(StringComparer.Ordinal);
            internal readonly HashSet<Object> SessionProtected = new HashSet<Object>();
            internal bool Dirty;
        }

        static LiveLinkAssetStore()
        {
            AssemblyReloadEvents.beforeAssemblyReload += ClearCache;
            EditorApplication.projectChanged += ClearProjectMaterialCache;
        }

        internal static void ClearCache()
        {
            Handles.Clear();
            projectMaterials = null;
        }

        static void ClearProjectMaterialCache() => projectMaterials = null;

        internal static Material FindProjectMaterialByName(string materialName)
        {
            if (string.IsNullOrWhiteSpace(materialName) || materialName == "Material" ||
                materialName.StartsWith("BUL_", StringComparison.Ordinal))
                return null;

            if (projectMaterials == null)
            {
                projectMaterials = new Dictionary<string, Material>(StringComparer.Ordinal);
                string dataPrefix = LiveLinkCodec.DataFolder + "/";
                string exportPrefix = ExportFolder + "/";
                foreach (string guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets" }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) ||
                        path.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith(exportPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string name = Path.GetFileNameWithoutExtension(path);
                    if (string.IsNullOrEmpty(name) || name == "Material" || name.StartsWith("BUL_", StringComparison.Ordinal))
                        continue;
                    if (projectMaterials.ContainsKey(name))
                    {
                        projectMaterials[name] = null;
                        continue;
                    }
                    Material mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (mat != null) projectMaterials[name] = mat;
                }
            }

            return projectMaterials.TryGetValue(materialName, out Material found) && found != null ? found : null;
        }

        internal static string ContainerId(LiveLinkRoot root) =>
            Guid.TryParse(root.prefabContainerId, out _) ? root.prefabContainerId : root.linkId;

        internal static bool HasDirtyContainers
        {
            get
            {
                foreach (ContainerHandle handle in Handles.Values)
                    if (handle.Dirty && handle.MainAsset != null) return true;
                return false;
            }
        }

        internal static ContainerHandle EnsureContainer(LiveLinkRoot root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            string id = Guid.Parse(ContainerId(root)).ToString("N");
            if (Handles.TryGetValue(id, out ContainerHandle cached) && cached.MainAsset != null &&
                AssetDatabase.GetAssetPath(cached.MainAsset) == cached.AssetPath)
                return cached;

            if (!AssetDatabase.IsValidFolder(LiveLinkCodec.DataFolder))
                AssetDatabase.CreateFolder("Assets", "BlenderUnityLiveData");

            ContainerHandle existing = FindExistingContainer(id);
            if (existing != null) return existing;

            PrefabStage stage = PrefabStageUtility.GetPrefabStage(root.gameObject);
            string rawName = stage != null && !string.IsNullOrEmpty(stage.assetPath)
                ? Path.GetFileNameWithoutExtension(stage.assetPath)
                : root.gameObject.scene.name;
            string safeScene = string.IsNullOrEmpty(rawName) ? "LiveLink"
                : string.Join("_", rawName.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
            if (string.IsNullOrEmpty(safeScene)) safeScene = "LiveLink";

            string basePath = $"{LiveLinkCodec.DataFolder}/{safeScene}_{id.Substring(0, 8)}.asset";
            string path = AssetDatabase.GenerateUniqueAssetPath(basePath);

            var container = ScriptableObject.CreateInstance<LiveLinkAssetContainer>();
            container.name = Path.GetFileNameWithoutExtension(path);
            container.linkId = id;
            AssetDatabase.CreateAsset(container, path);

            var created = new ContainerHandle
            {
                LinkId = id,
                AssetPath = path,
                MainAsset = container
            };
            Handles[id] = created;
            return created;
        }

        internal static ContainerHandle FindExistingContainer(string linkId)
        {
            if (!Guid.TryParse(linkId, out Guid parsed)) return null;
            string id = parsed.ToString("N");

            if (Handles.TryGetValue(id, out ContainerHandle cached) && cached.MainAsset != null &&
                AssetDatabase.GetAssetPath(cached.MainAsset) == cached.AssetPath)
                return cached;

            if (!AssetDatabase.IsValidFolder(LiveLinkCodec.DataFolder)) return null;

            string[] guids = AssetDatabase.FindAssets("t:LiveLinkAssetContainer", new[] { LiveLinkCodec.DataFolder });
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var main = AssetDatabase.LoadMainAssetAtPath(path) as LiveLinkAssetContainer;
                if (main == null || !Guid.TryParse(main.linkId, out Guid foundId) || foundId.ToString("N") != id)
                    continue;

                var handle = new ContainerHandle
                {
                    LinkId = id,
                    AssetPath = path,
                    MainAsset = main
                };
                var indexed = new HashSet<Object>();
                if (main.entries != null)
                {
                    foreach (var entry in main.entries)
                    {
                        if (string.IsNullOrEmpty(entry.key) || entry.asset == null) continue;
                        if (entry.asset is Mesh m && !handle.Meshes.ContainsKey(entry.key))
                        {
                            handle.Meshes.Add(entry.key, m);
                            indexed.Add(m);
                        }
                        else if (entry.asset is Material mat && !handle.Materials.ContainsKey(entry.key))
                        {
                            handle.Materials.Add(entry.key, mat);
                            indexed.Add(mat);
                        }
                    }
                }
                foreach (Object sub in AssetDatabase.LoadAllAssetsAtPath(path))
                {
                    if (sub == null || sub == main || indexed.Contains(sub)) continue;
                    if (sub is Mesh mesh && !handle.Meshes.ContainsKey(mesh.name))
                        handle.Meshes.Add(mesh.name, mesh);
                    else if (sub is Material material && !handle.Materials.ContainsKey(material.name))
                        handle.Materials.Add(material.name, material);
                }
                Handles[id] = handle;
                return handle;
            }
            return null;
        }

        internal static Mesh FindMesh(ContainerHandle handle, string key)
        {
            if (handle == null || string.IsNullOrEmpty(key)) return null;
            if (handle.Meshes.TryGetValue(key, out Mesh mesh))
            {
                if (mesh != null) return mesh;
                handle.Meshes.Remove(key);
            }
            return null;
        }

        internal static Material FindMaterial(ContainerHandle handle, string key)
        {
            if (handle == null || string.IsNullOrEmpty(key)) return null;
            if (handle.Materials.TryGetValue(key, out Material material))
            {
                if (material != null) return material;
                handle.Materials.Remove(key);
            }
            return null;
        }

        internal static void AddMesh(ContainerHandle handle, string key, Mesh mesh, Action beginAssetBatch)
        {
            beginAssetBatch?.Invoke();
            AssetDatabase.AddObjectToAsset(mesh, handle.MainAsset);
            handle.Meshes[key] = mesh;
            SetContainerEntry(handle.MainAsset, key, mesh);
            handle.SessionProtected.Add(mesh);
            MarkDirty(handle, mesh);
        }

        internal static void AddMaterial(ContainerHandle handle, string key, Material material, Action beginAssetBatch)
        {
            beginAssetBatch?.Invoke();
            AssetDatabase.AddObjectToAsset(material, handle.MainAsset);
            handle.Materials[key] = material;
            SetContainerEntry(handle.MainAsset, key, material);
            handle.SessionProtected.Add(material);
            MarkDirty(handle, material);
        }

        static void SetContainerEntry(LiveLinkAssetContainer container, string key, Object asset)
        {
            if (container == null || string.IsNullOrEmpty(key) || asset == null) return;
            container.entries ??= new List<LiveLinkAssetContainer.AssetEntry>();
            for (int i = container.entries.Count - 1; i >= 0; i--)
            {
                var entry = container.entries[i];
                if (entry.asset == null || entry.key == key || entry.asset == asset)
                    container.entries.RemoveAt(i);
            }
            container.entries.Add(new LiveLinkAssetContainer.AssetEntry { key = key, asset = asset });
        }

        internal static void ProtectUsedSubAssets(LiveLinkRoot root)
        {
            if (root == null || !Guid.TryParse(root.linkId, out _)) return;
            ContainerHandle handle = FindExistingContainer(ContainerId(root));
            if (handle == null || handle.MainAsset == null) return;
            var used = new HashSet<Object>();
            CollectUsedAssetsInHierarchy(root.gameObject, used);
            if (root.syncScope != null && !root.syncScope.IsChildOf(root.transform))
                CollectUsedAssetsInHierarchy(root.syncScope.gameObject, used);
            foreach (Object obj in used)
            {
                if ((obj is Mesh || obj is Material) && string.Equals(AssetDatabase.GetAssetPath(obj), handle.AssetPath, StringComparison.OrdinalIgnoreCase))
                    handle.SessionProtected.Add(obj);
            }
        }

        internal static void ClearSessionProtection(LiveLinkRoot root)
        {
            if (root == null) return;
            if (Guid.TryParse(ContainerId(root), out Guid parsed) && Handles.TryGetValue(parsed.ToString("N"), out ContainerHandle handle))
                handle.SessionProtected.Clear();
        }

        internal static void ClearSessionProtection(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return;
            foreach (GameObject go in scene.GetRootGameObjects())
                foreach (LiveLinkRoot root in go.GetComponentsInChildren<LiveLinkRoot>(true))
                    if (!PrefabUtility.IsPartOfPrefabInstance(root)) ClearSessionProtection(root);
        }

        internal static void MarkDirty(ContainerHandle handle, Object subAsset = null)
        {
            if (handle == null || handle.MainAsset == null) return;
            if (subAsset != null) EditorUtility.SetDirty(subAsset);
            EditorUtility.SetDirty(handle.MainAsset);
            handle.Dirty = true;
        }

        internal static void SaveDirty()
        {
            foreach (ContainerHandle handle in Handles.Values)
            {
                if (!handle.Dirty || handle.MainAsset == null) continue;
                LiveLinkMeshCache.SuppressContainerImport(handle.AssetPath);
                AssetDatabase.SaveAssetIfDirty(AssetDatabase.GUIDFromAssetPath(handle.AssetPath));
                handle.Dirty = false;
            }
        }

        internal static int PruneUnusedSubAssets(LiveLinkRoot root, GameObject savedPrefab = null, bool ignoreSessionProtection = false)
        {
            if (root == null || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling ||
                !Guid.TryParse(root.linkId, out _))
                return 0;

            ContainerHandle handle = FindExistingContainer(ContainerId(root));
            if (handle == null || handle.MainAsset == null) return 0;

            // Prefab Auto Save can run for a transform change with no orphaned sub-assets.
            var usedInRoot = new HashSet<Object>();
            CollectUsedAssetsInHierarchy(root.gameObject, usedInRoot);
            if (root.syncScope != null && !root.syncScope.IsChildOf(root.transform))
                CollectUsedAssetsInHierarchy(root.syncScope.gameObject, usedInRoot);
            var unused = AssetDatabase.LoadAllAssetsAtPath(handle.AssetPath)
                .Where(sub => sub != null && (sub is Mesh || sub is Material) && !usedInRoot.Contains(sub))
                .ToList();
            if (unused.Count == 0) return 0;

            HashSet<Object> used = CollectUsedAssetsInLoadedScenes();
            // A deferred post-save pass must protect references in both the edited stage and the saved asset.
            if (savedPrefab != null) CollectUsedAssetsInHierarchy(savedPrefab, used, includeSerializedReferences: true);
            unused.RemoveAll(used.Contains);
            if (!ignoreSessionProtection && handle.SessionProtected.Count > 0)
                unused.RemoveAll(handle.SessionProtected.Contains);
            if (unused.Count == 0 || HasDirectExternalReference(handle.AssetPath)) return 0;

            foreach (Object sub in unused)
                RemoveSubAsset(handle, sub);
            MarkDirty(handle);
            return unused.Count;
        }

        internal static void RemoveSubAsset(ContainerHandle handle, Object sub)
        {
            if (handle == null || sub == null) return;
            handle.SessionProtected.Remove(sub);
            if (sub is Mesh)
            {
                string keyToRemove = null;
                foreach (var pair in handle.Meshes)
                    if (pair.Value == sub) { keyToRemove = pair.Key; break; }
                if (keyToRemove != null) handle.Meshes.Remove(keyToRemove);
            }
            else if (sub is Material)
            {
                string keyToRemove = null;
                foreach (var pair in handle.Materials)
                    if (pair.Value == sub) { keyToRemove = pair.Key; break; }
                if (keyToRemove != null) handle.Materials.Remove(keyToRemove);
            }
            if (handle.MainAsset != null && handle.MainAsset.entries != null)
                handle.MainAsset.entries.RemoveAll(entry => entry.asset == sub || entry.asset == null);

            AssetDatabase.RemoveObjectFromAsset(sub);
            Object.DestroyImmediate(sub, allowDestroyingAssets: true);
        }

        internal static string RunInteractiveCleanup()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || LiveLinkService.IsBusy)
                throw new InvalidOperationException("Attendre la fin du mode Play, de la compilation ou de la synchronisation avant de nettoyer.");

            List<LiveLinkRoot> loadedRoots = CollectLoadedRoots();
            Dictionary<LiveLinkRoot, HashSet<string>> legacyByRoot = FindLegacyRoots(loadedRoots);
            HashSet<Object> usedInScenes = CollectUsedAssetsInLoadedScenes();

            int unusedSubAssets = 0;
            foreach (LiveLinkRoot root in loadedRoots)
            {
                if (!Guid.TryParse(root.linkId, out _)) continue;
                ContainerHandle handle = FindExistingContainer(ContainerId(root));
                if (handle == null || HasDirectExternalReference(handle.AssetPath)) continue;
                foreach (Object sub in AssetDatabase.LoadAllAssetsAtPath(handle.AssetPath))
                {
                    if (sub != null && sub != handle.MainAsset && (sub is Mesh || sub is Material) && !usedInScenes.Contains(sub))
                        unusedSubAssets++;
                }
            }

            var migratedLegacyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (HashSet<string> paths in legacyByRoot.Values)
                migratedLegacyPaths.UnionWith(paths);

            HashSet<string> externalRefs = CollectExternalDependencies();
            HashSet<string> activeContainers = CollectActiveContainerPaths(loadedRoots);
            HashSet<string> nonMigratedInMemoryPaths = CollectNonMigratedInMemoryPaths(legacyByRoot.Keys, migratedLegacyPaths);

            List<string> previewOrphans = FindOrphanFiles(activeContainers, externalRefs, nonMigratedInMemoryPaths);
            int previewEmptyFolders = CountEmptyOrOrphanFolders(previewOrphans);

            if (legacyByRoot.Count == 0 && unusedSubAssets == 0 && previewOrphans.Count == 0 && previewEmptyFolders == 0)
                return "Aucune donnée inutilisée dans Assets/BlenderUnityLiveData.";

            var lines = new List<string>();
            if (legacyByRoot.Count > 0)
                lines.Add($"• {legacyByRoot.Count} scène(s)/racine(s) à migrer vers un conteneur unique (.asset)");
            if (unusedSubAssets > 0)
                lines.Add($"• {unusedSubAssets} sous-asset(s) inutilisé(s) à purger");
            if (previewOrphans.Count > 0)
                lines.Add($"• {previewOrphans.Count} fichier(s) orphelin(s) à supprimer");
            if (previewEmptyFolders > 0)
                lines.Add($"• {previewEmptyFolders} dossier(s) vide(s) à supprimer");
            if (legacyByRoot.Keys.Any(r => !string.IsNullOrEmpty(r.gameObject.scene.path)))
                lines.Add("\nLes scènes modifiées par la migration seront sauvegardées avant de supprimer les anciens fichiers.");

            string prompt = "Actions prévues dans Assets/BlenderUnityLiveData :\n\n" + string.Join("\n", lines);
            if (!EditorUtility.DisplayDialog("Nettoyer BlenderUnityLiveData", prompt, "Nettoyer", "Annuler"))
                return "";

            int migratedCount = 0;
            var scenesToSave = new HashSet<Scene>();
            foreach (var pair in legacyByRoot)
            {
                if (MigrateLegacyRoot(pair.Key, pair.Value))
                {
                    migratedCount++;
                    Scene scene = pair.Key.gameObject.scene;
                    if (!string.IsNullOrEmpty(scene.path)) scenesToSave.Add(scene);
                }
            }
            SaveDirty();

            foreach (Scene scene in scenesToSave)
            {
                if (!EditorSceneManager.SaveScene(scene))
                    throw new InvalidOperationException("Sauvegarde de la scène annulée : les anciens fichiers ont été conservés.");
            }

            int prunedCount = 0;
            foreach (LiveLinkRoot root in loadedRoots)
                if (!root.gameObject.scene.isDirty) prunedCount += PruneUnusedSubAssets(root, ignoreSessionProtection: true);
            SaveDirty();

            HashSet<string> liveContainers = CollectActiveContainerPaths(loadedRoots);
            HashSet<string> liveScenePaths = CollectInMemoryAssetPaths(CollectUsedAssetsInLoadedScenes());
            List<string> orphanFiles = FindOrphanFiles(liveContainers, externalRefs, liveScenePaths);

            int deletedFiles = 0;
            if (orphanFiles.Count > 0)
            {
                var failed = new List<string>();
                AssetDatabase.DeleteAssets(orphanFiles.ToArray(), failed);
                deletedFiles = orphanFiles.Count - failed.Count;
                if (failed.Count > 0)
                    Debug.LogWarning("Blender Unity Live : certains fichiers n'ont pas pu être supprimés : " + string.Join(", ", failed));
            }

            int deletedFolders = DeleteEmptyFolders();

            var summary = new List<string>();
            if (migratedCount > 0) summary.Add($"{migratedCount} racine(s) migrée(s)");
            if (prunedCount > 0) summary.Add($"{prunedCount} sous-asset(s) purgé(s)");
            if (deletedFiles > 0) summary.Add($"{deletedFiles} fichier(s) supprimé(s)");
            if (deletedFolders > 0) summary.Add($"{deletedFolders} dossier(s) supprimé(s)");
            return summary.Count > 0
                ? "Nettoyage terminé : " + string.Join(", ", summary) + "."
                : "Aucune donnée inutilisée dans Assets/BlenderUnityLiveData.";
        }

        static bool IsLegacyPath(string path)
        {
            string prefix = LiveLinkCodec.DataFolder + "/";
            return !string.IsNullOrEmpty(path) &&
                   path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                   path.IndexOf('/', prefix.Length) >= 0;
        }

        static List<LiveLinkRoot> CollectLoadedRoots()
        {
            var roots = new List<LiveLinkRoot>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (GameObject go in scene.GetRootGameObjects())
                    foreach (LiveLinkRoot root in go.GetComponentsInChildren<LiveLinkRoot>(true))
                        if (!PrefabUtility.IsPartOfPrefabInstance(root)) roots.Add(root);
            }
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.prefabContentsRoot != null &&
                stage.prefabContentsRoot.TryGetComponent<LiveLinkRoot>(out var prefabRoot))
                roots.Add(prefabRoot);
            return roots;
        }

        static HashSet<Object> CollectUsedAssetsInLoadedScenes()
        {
            var used = new HashSet<Object>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (GameObject rootGo in scene.GetRootGameObjects())
                    CollectUsedAssetsInHierarchy(rootGo, used, includeSerializedReferences: true);
            }
            AddAssetsFromOpenPrefabStage(used, includeSerializedReferences: true);
            return used;
        }

        static void AddAssetsFromOpenPrefabStage(HashSet<Object> used, bool includeSerializedReferences = false)
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.prefabContentsRoot != null)
                CollectUsedAssetsInHierarchy(stage.prefabContentsRoot, used, includeSerializedReferences);
        }

        static void CollectUsedAssetsInHierarchy(GameObject rootGo, HashSet<Object> used, bool includeSerializedReferences = false)
        {
            if (includeSerializedReferences)
            {
                var components = rootGo.GetComponentsInChildren<Component>(true);
                var targets = components.Where(component => component != null).Cast<Object>().Append(rootGo).ToArray();
                foreach (Object dependency in EditorUtility.CollectDependencies(targets))
                    if (dependency is Mesh || dependency is Material) used.Add(dependency);
            }
            foreach (MeshFilter filter in rootGo.GetComponentsInChildren<MeshFilter>(true))
                if (filter.sharedMesh != null) used.Add(filter.sharedMesh);
            foreach (MeshCollider collider in rootGo.GetComponentsInChildren<MeshCollider>(true))
                if (collider.sharedMesh != null) used.Add(collider.sharedMesh);
            foreach (SkinnedMeshRenderer skin in rootGo.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (skin.sharedMesh != null) used.Add(skin.sharedMesh);
            foreach (Renderer renderer in rootGo.GetComponentsInChildren<Renderer>(true))
                foreach (Material mat in renderer.sharedMaterials)
                    if (mat != null) used.Add(mat);
        }

        static Dictionary<LiveLinkRoot, HashSet<string>> FindLegacyRoots(List<LiveLinkRoot> loadedRoots)
        {
            var result = new Dictionary<LiveLinkRoot, HashSet<string>>();
            foreach (LiveLinkRoot root in loadedRoots)
            {
                if (root == null || PrefabStageUtility.GetPrefabStage(root.gameObject) != null || !Guid.TryParse(root.linkId, out Guid parsed)) continue;
                string rootPrefix = $"{LiveLinkCodec.DataFolder}/{parsed:N}/";
                var legacyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var underRoot = new HashSet<Object>();
                CollectUsedAssetsInHierarchy(root.gameObject, underRoot);
                foreach (Object obj in underRoot)
                {
                    string path = AssetDatabase.GetAssetPath(obj);
                    if (IsLegacyPath(path)) legacyPaths.Add(path);
                }

                var inScene = new HashSet<Object>();
                foreach (GameObject go in root.gameObject.scene.GetRootGameObjects())
                    CollectUsedAssetsInHierarchy(go, inScene);
                foreach (Object obj in inScene)
                {
                    string path = AssetDatabase.GetAssetPath(obj);
                    if (!string.IsNullOrEmpty(path) && path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        legacyPaths.Add(path);
                }

                if (legacyPaths.Count > 0) result.Add(root, legacyPaths);
            }
            return result;
        }

        static bool MigrateLegacyRoot(LiveLinkRoot root, HashSet<string> legacyPaths)
        {
            if (root == null || legacyPaths.Count == 0) return false;
            ContainerHandle handle = EnsureContainer(root);
            var migratedMap = new Dictionary<Object, Object>();
            Scene scene = root.gameObject.scene;
            bool changed = false;

            foreach (GameObject rootGo in scene.GetRootGameObjects())
            {
                foreach (MeshFilter filter in rootGo.GetComponentsInChildren<MeshFilter>(true))
                {
                    Mesh migrated = MigrateResource(filter.sharedMesh, legacyPaths, handle, migratedMap);
                    if (migrated != null && migrated != filter.sharedMesh)
                    {
                        filter.sharedMesh = migrated;
                        EditorUtility.SetDirty(filter);
                        changed = true;
                    }
                }
                foreach (MeshCollider collider in rootGo.GetComponentsInChildren<MeshCollider>(true))
                {
                    Mesh migrated = MigrateResource(collider.sharedMesh, legacyPaths, handle, migratedMap);
                    if (migrated != null && migrated != collider.sharedMesh)
                    {
                        collider.sharedMesh = migrated;
                        EditorUtility.SetDirty(collider);
                        changed = true;
                    }
                }
                foreach (SkinnedMeshRenderer skin in rootGo.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    Mesh migrated = MigrateResource(skin.sharedMesh, legacyPaths, handle, migratedMap);
                    if (migrated != null && migrated != skin.sharedMesh)
                    {
                        skin.sharedMesh = migrated;
                        EditorUtility.SetDirty(skin);
                        changed = true;
                    }
                }
                foreach (Renderer renderer in rootGo.GetComponentsInChildren<Renderer>(true))
                {
                    Material[] materials = renderer.sharedMaterials;
                    bool matChanged = false;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        Material migrated = MigrateResource(materials[i], legacyPaths, handle, migratedMap);
                        if (migrated != null && migrated != materials[i])
                        {
                            materials[i] = migrated;
                            matChanged = true;
                        }
                    }
                    if (matChanged)
                    {
                        renderer.sharedMaterials = materials;
                        EditorUtility.SetDirty(renderer);
                        changed = true;
                    }
                }
            }

            if (changed) EditorSceneManager.MarkSceneDirty(scene);
            return changed;
        }

        static T MigrateResource<T>(T source, HashSet<string> legacyPaths, ContainerHandle handle, Dictionary<Object, Object> map) where T : Object
        {
            if (source == null) return null;
            string path = AssetDatabase.GetAssetPath(source);
            if (!legacyPaths.Contains(path)) return source;
            if (map.TryGetValue(source, out Object existing)) return (T)existing;

            if (source is Mesh sourceMesh)
            {
                Mesh reuse = FindMesh(handle, sourceMesh.name);
                if (reuse != null)
                {
                    map.Add(source, reuse);
                    return reuse as T;
                }
                Mesh copy = Object.Instantiate(sourceMesh);
                copy.name = sourceMesh.name;
                copy.hideFlags = HideFlags.None;
                AddMesh(handle, sourceMesh.name, copy, null);
                map.Add(source, copy);
                return copy as T;
            }
            if (source is Material sourceMat)
            {
                Material reuse = FindMaterial(handle, sourceMat.name);
                if (reuse != null)
                {
                    map.Add(source, reuse);
                    return reuse as T;
                }
                Material copy = Object.Instantiate(sourceMat);
                copy.name = sourceMat.name;
                copy.hideFlags = HideFlags.None;
                AddMaterial(handle, sourceMat.name, copy, null);
                map.Add(source, copy);
                return copy as T;
            }
            return source;
        }

        static HashSet<string> CollectActiveContainerPaths(List<LiveLinkRoot> loadedRoots)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LiveLinkRoot root in loadedRoots)
            {
                if (root == null || !Guid.TryParse(root.linkId, out _)) continue;
                ContainerHandle handle = FindExistingContainer(ContainerId(root));
                if (handle != null && !string.IsNullOrEmpty(handle.AssetPath))
                    result.Add(handle.AssetPath);
            }
            return result;
        }

        static List<string> CollectExternalCandidatePaths(string extraExcludedPath = null, bool includeLoadedScenes = false)
        {
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!includeLoadedScenes)
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    Scene scene = SceneManager.GetSceneAt(i);
                    if (!string.IsNullOrEmpty(scene.path)) excluded.Add(scene.path);
                }
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && !string.IsNullOrEmpty(stage.assetPath))
                excluded.Add(stage.assetPath);
            if (!string.IsNullOrEmpty(extraExcludedPath))
                excluded.Add(extraExcludedPath);

            string dataPrefix = LiveLinkCodec.DataFolder + "/";
            var candidates = new List<string>();
            foreach (string path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) continue;
                if (path.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (excluded.Contains(path)) continue;
                if (ReferenceExtensions.Contains(Path.GetExtension(path))) candidates.Add(path);
            }
            return candidates;
        }

        internal static bool HasDirectExternalReference(string assetPath, string extraExcludedPath = null, bool includeLoadedScenes = false)
        {
            if (string.IsNullOrEmpty(assetPath)) return false;
            List<string> candidates = CollectExternalCandidatePaths(extraExcludedPath, includeLoadedScenes);
            if (candidates.Count == 0) return false;
            foreach (string dep in AssetDatabase.GetDependencies(candidates.ToArray(), false))
                if (string.Equals(dep, assetPath, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        static HashSet<string> CollectExternalDependencies()
        {
            var external = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> candidates = CollectExternalCandidatePaths();
            if (candidates.Count == 0) return external;

            string dataPrefix = LiveLinkCodec.DataFolder + "/";
            foreach (string dep in AssetDatabase.GetDependencies(candidates.ToArray(), true))
                if (dep.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase))
                    external.Add(dep);
            return external;
        }

        static HashSet<string> CollectNonMigratedInMemoryPaths(IEnumerable<LiveLinkRoot> migratedRoots, HashSet<string> migratedLegacyPaths)
        {
            var migratedScenes = new HashSet<Scene>();
            foreach (LiveLinkRoot root in migratedRoots)
                if (root != null) migratedScenes.Add(root.gameObject.scene);

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                var usedInScene = new HashSet<Object>();
                foreach (GameObject go in scene.GetRootGameObjects())
                    CollectUsedAssetsInHierarchy(go, usedInScene);

                bool isMigratedScene = migratedScenes.Contains(scene);
                foreach (Object obj in usedInScene)
                {
                    string path = AssetDatabase.GetAssetPath(obj);
                    if (string.IsNullOrEmpty(path)) continue;
                    if (isMigratedScene && migratedLegacyPaths.Contains(path)) continue;
                    paths.Add(path);
                }
            }
            var usedInStage = new HashSet<Object>();
            AddAssetsFromOpenPrefabStage(usedInStage);
            foreach (Object obj in usedInStage)
            {
                string path = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(path)) paths.Add(path);
            }
            return paths;
        }

        static HashSet<string> CollectInMemoryAssetPaths(HashSet<Object> objects)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Object obj in objects)
            {
                string path = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(path)) paths.Add(path);
            }
            return paths;
        }

        static List<string> FindOrphanFiles(HashSet<string> activeContainers, HashSet<string> externalRefs, HashSet<string> inMemoryPaths)
        {
            var orphans = new List<string>();
            if (!AssetDatabase.IsValidFolder(LiveLinkCodec.DataFolder)) return orphans;

            string dataPrefix = LiveLinkCodec.DataFolder + "/";
            foreach (string path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (AssetDatabase.IsValidFolder(path)) continue;
                if (activeContainers.Contains(path) || externalRefs.Contains(path) || inMemoryPaths.Contains(path)) continue;
                orphans.Add(path);
            }
            return orphans;
        }

        static int CountEmptyOrOrphanFolders(List<string> orphanFiles)
        {
            if (!AssetDatabase.IsValidFolder(LiveLinkCodec.DataFolder)) return 0;
            var orphanSet = new HashSet<string>(orphanFiles, StringComparer.OrdinalIgnoreCase);
            string dataPrefix = LiveLinkCodec.DataFolder + "/";
            var keptFiles = new List<string>();
            var folders = new List<string>();

            foreach (string path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (AssetDatabase.IsValidFolder(path)) folders.Add(path);
                else if (!orphanSet.Contains(path)) keptFiles.Add(path);
            }

            int count = 0;
            foreach (string folder in folders)
            {
                string folderPrefix = folder + "/";
                if (!keptFiles.Any(file => file.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)))
                    count++;
            }
            if (keptFiles.Count == 0) count++;
            return count;
        }

        static int DeleteEmptyFolders()
        {
            if (!AssetDatabase.IsValidFolder(LiveLinkCodec.DataFolder)) return 0;
            string dataPrefix = LiveLinkCodec.DataFolder + "/";
            var folders = new List<string>();
            var remainingFiles = new List<string>();

            foreach (string path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (AssetDatabase.IsValidFolder(path)) folders.Add(path);
                else remainingFiles.Add(path);
            }

            folders.Sort((a, b) => b.Length.CompareTo(a.Length));
            int deleted = 0;
            foreach (string folder in folders)
            {
                string folderPrefix = folder + "/";
                if (remainingFiles.Any(file => file.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (AssetDatabase.DeleteAsset(folder)) deleted++;
            }

            if (remainingFiles.Count == 0 && AssetDatabase.IsValidFolder(LiveLinkCodec.DataFolder))
            {
                if (AssetDatabase.DeleteAsset(LiveLinkCodec.DataFolder))
                {
                    ClearCache();
                    deleted++;
                }
            }
            return deleted;
        }
    }
}
