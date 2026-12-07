using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace BlenderUnityLive.Editor
{
    /// <summary>All calls must run on Unity's editor thread.</summary>
    public static class LiveLinkCodec
    {
        internal const string DataFolder = "Assets/BlenderUnityLiveData";
        static readonly Quaternion ComponentRotation = Quaternion.Euler(90, 0, 0);
        const string ImportUndo = "Synchroniser le prefab Blender";
        public static bool AssetsDirty => LiveLinkAssetStore.HasDirtyContainers;

        public static Dictionary<string, LiveLinkObject> Discover(LiveLinkRoot root) => Discover(root, true, false);

        internal static Transform ActiveRoot(LiveLinkRoot root) =>
            root == null ? null : (root.syncScope != null ? root.syncScope : root.transform);

        internal static Matrix4x4 ScopeFrameMatrix(LiveLinkRoot root)
        {
            if (root == null) return Matrix4x4.identity;
            Transform scope = ActiveRoot(root);
            if (IncludeScopeSelf(root))
                return scope.parent != null ? scope.parent.localToWorldMatrix : Matrix4x4.identity;
            return scope.localToWorldMatrix;
        }

        internal static bool HasDirectSyncComponent(Transform t) =>
            t != null && (t.TryGetComponent<MeshFilter>(out _) || t.TryGetComponent<Camera>(out _) || t.TryGetComponent<Light>(out _));

        internal static bool IncludeScopeSelf(LiveLinkRoot root) =>
            root != null && root.syncScope != null && root.syncScope != root.transform && HasDirectSyncComponent(root.syncScope);

        internal static int CountScopeObjects(LiveLinkRoot root, Transform scope, bool prefab)
        {
            if (scope == null) return 0;
            var stack = new Stack<Transform>();
            if (root != null && scope != root.transform && HasDirectSyncComponent(scope))
                stack.Push(scope);
            else
                foreach (Transform child in scope)
                    stack.Push(child);
            int count = 0;
            while (stack.Count > 0)
            {
                Transform current = stack.Pop();
                if (current.TryGetComponent<LiveLinkGenerated>(out _) || IsProtectedBranch(current, prefab)) continue;
                count++;
                foreach (Transform child in current) stack.Push(child);
            }
            return count;
        }

        internal static string ValidateSyncScope(LiveLinkRoot root, Transform scope, bool prefab)
        {
            if (root == null || scope == null || scope == root.transform) return null;
            if (EditorUtility.IsPersistent(scope))
                return "Le groupe cible doit appartenir à la scène ou au prefab ouvert.";
            if (scope.gameObject.scene != root.gameObject.scene)
                return "Le groupe cible doit appartenir à la même scène que la racine liée.";
            if (scope.TryGetComponent<LiveLinkGenerated>(out _) || scope.TryGetComponent<LiveLinkRoot>(out _))
                return "Cet objet interne ne peut pas être utilisé comme groupe cible.";
            if (PrefabUtility.IsPartOfPrefabInstance(scope.gameObject))
                return "Pour synchroniser un Prefab, ouvrir le Prefab en mode édition (ou décompacter l'instance).";
            if (prefab && !scope.IsChildOf(root.transform))
                return "En mode Prefab, le groupe cible doit être un enfant de la racine du Prefab.";
            for (Transform cursor = scope; cursor != null && cursor != root.transform; cursor = cursor.parent)
            {
                if (cursor.TryGetComponent<LiveLinkGenerated>(out _))
                    return "Cet objet interne ne peut pas être utilisé comme groupe cible.";
                if (cursor.TryGetComponent<LiveLinkRoot>(out _) || PrefabUtility.IsPartOfPrefabInstance(cursor.gameObject))
                    return prefab
                        ? "Le groupe cible se trouve dans une branche Prefab protégée."
                        : "Pour synchroniser un Prefab, ouvrir le Prefab en mode édition (ou décompacter l'instance).";
            }
            return null;
        }

        internal static int EnsureReadableMeshes(Transform scopeRoot, bool prefab, bool includeSelf = false)
        {
            if (scopeRoot == null) return 0;
            if (includeSelf) return EnsureReadableMeshesCore(new[] { scopeRoot }, prefab);
            var children = new List<Transform>();
            foreach (Transform child in scopeRoot)
                if (!child.TryGetComponent<LiveLinkGenerated>(out _) && !IsProtectedBranch(child, prefab))
                    children.Add(child);
            return EnsureReadableMeshesCore(children, prefab);
        }

        internal static int EnsureReadableMeshes(IEnumerable<GameObject> roots, bool prefab)
        {
            if (roots == null) return 0;
            var list = new List<Transform>();
            foreach (GameObject go in roots)
                if (go != null) list.Add(go.transform);
            return EnsureReadableMeshesCore(list, prefab);
        }

        static int EnsureReadableMeshesCore(IEnumerable<Transform> startTransforms, bool prefab)
        {
            var targets = new List<(string name, Mesh mesh)>();
            var stack = new Stack<Transform>();
            foreach (Transform t in startTransforms)
                if (t != null) stack.Push(t);

            var importersToEnable = new List<ModelImporter>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (stack.Count > 0)
            {
                Transform current = stack.Pop();
                if (current.TryGetComponent<LiveLinkGenerated>(out _) || IsProtectedBranch(current, prefab)) continue;
                Mesh mesh = null;
                if (current.TryGetComponent<MeshFilter>(out var filter)) mesh = filter.sharedMesh;
                else if (current.TryGetComponent<SkinnedMeshRenderer>(out var skinned)) mesh = skinned.sharedMesh;
                if (mesh != null && !mesh.isReadable)
                {
                    targets.Add((current.gameObject.name, mesh));
                    string assetPath = AssetDatabase.GetAssetPath(mesh);
                    if (!string.IsNullOrEmpty(assetPath) && assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) &&
                        seenPaths.Add(assetPath) && AssetImporter.GetAtPath(assetPath) is ModelImporter importer && !importer.isReadable)
                        importersToEnable.Add(importer);
                }
                foreach (Transform child in current) stack.Push(child);
            }

            int enabledCount = 0;
            if (importersToEnable.Count > 0)
            {
                using (new AssetDatabase.AssetEditingScope())
                {
                    foreach (ModelImporter importer in importersToEnable)
                    {
                        try
                        {
                            importer.isReadable = true;
                            importer.SaveAndReimport();
                            enabledCount++;
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning("Blender Unity Live : impossible d'activer Read/Write sur " + importer.assetPath + " : " + ex.Message);
                        }
                    }
                }
            }

            var unfixable = new List<string>();
            foreach (var (name, mesh) in targets)
            {
                if (mesh == null) continue;
                if (!mesh.isReadable)
                    unfixable.Add(name);
                else
                    LiveLinkMeshCache.Invalidate(mesh);
            }

            if (unfixable.Count > 0)
            {
                string[] sample = unfixable.Distinct().Take(5).ToArray();
                Debug.LogWarning(
                    "Blender Unity Live : impossible d'activer Read/Write automatiquement sur : " + string.Join(", ", sample) +
                    (unfixable.Distinct().Count() > 5 ? "…" : "") +
                    ". Ces maillages seront exportés comme vides.");
            }
            return enabledCount;
        }

        internal static Dictionary<string, LiveLinkObject> Discover(LiveLinkRoot root, bool registerMissing = true, bool recordUndo = false,
            Func<string, LiveLinkObject> preferredMarker = null)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (registerMissing && !Guid.TryParse(root.linkId, out _)) root.linkId = Guid.NewGuid().ToString("N");
            var result = new Dictionary<string, LiveLinkObject>();
            bool prefab = PrefabStageUtility.GetPrefabStage(root.gameObject) != null;
            Transform scopeRoot = ActiveRoot(root);
            if (IncludeScopeSelf(root))
                DiscoverRecursive(scopeRoot, root, scopeRoot, result, prefab, registerMissing, recordUndo, preferredMarker);
            else
                foreach (Transform child in scopeRoot)
                    DiscoverRecursive(child, root, scopeRoot, result, prefab, registerMissing, recordUndo, preferredMarker);
            return result;
        }

        internal static bool IsProtectedBranch(Transform transform, bool prefab = false) =>
            transform.TryGetComponent<LiveLinkRoot>(out _) || PrefabUtility.IsPartOfPrefabInstance(transform.gameObject);

        static void DiscoverRecursive(Transform transform, LiveLinkRoot root, Transform scopeRoot, Dictionary<string, LiveLinkObject> result,
            bool prefab, bool registerMissing, bool recordUndo, Func<string, LiveLinkObject> preferredMarker)
        {
            if (transform.TryGetComponent<LiveLinkGenerated>(out _) || IsProtectedBranch(transform, prefab)) return;
            if (!transform.TryGetComponent<LiveLinkObject>(out var marker))
            {
                if (!registerMissing) return;
                marker = recordUndo ? Undo.AddComponent<LiveLinkObject>(transform.gameObject) : transform.gameObject.AddComponent<LiveLinkObject>();
            }
            bool duplicateOfExisting = !string.IsNullOrEmpty(marker.id) && preferredMarker != null &&
                preferredMarker(marker.id) is LiveLinkObject owner && owner != null && owner != marker &&
                owner.transform.IsChildOf(scopeRoot);
            if (!Guid.TryParse(marker.id, out _) || result.ContainsKey(marker.id) || duplicateOfExisting)
            {
                if (!registerMissing) return;
                if (recordUndo) Undo.RecordObject(marker, ImportUndo);
                marker.id = Guid.NewGuid().ToString("N");
                EditorUtility.SetDirty(marker);
                EditorSceneManager.MarkSceneDirty(root.gameObject.scene);
            }
            result.Add(marker.id, marker);
            if (!prefab) CanonicalizeComponent(transform.gameObject);
            foreach (Transform child in transform) DiscoverRecursive(child, root, scopeRoot, result, prefab, registerMissing, recordUndo, preferredMarker);
        }

        static void CanonicalizeComponent(GameObject go)
        {
            if (go.TryGetComponent<MeshFilter>(out _)) return;
            go.TryGetComponent<Camera>(out var camera);
            go.TryGetComponent<Light>(out var light);
            if (camera == null && light == null) return;
            // Correct the canonical pivot while preserving the component's world pose.
            var children = new List<Transform>();
            foreach (Transform child in go.transform) children.Add(child);
            var matrices = children.Select(t => (t.position, t.rotation)).ToArray();
            Undo.RecordObject(go.transform, ImportUndo);
            go.transform.localRotation *= Quaternion.Inverse(ComponentRotation);
            for (int i = 0; i < children.Count; i++)
            {
                Undo.RecordObject(children[i], ImportUndo);
                children[i].SetPositionAndRotation(matrices[i].position, matrices[i].rotation);
            }
            GameObject generated = ComponentObject(go, true, undo: true);
            if (camera != null)
            {
                if (!generated.TryGetComponent<Camera>(out var copy))
                    copy = Undo.AddComponent<Camera>(generated);
                if (copy != null) EditorUtility.CopySerialized(camera, copy);
                DestroyDependentComponent(go, "UniversalAdditionalCameraData");
                Undo.DestroyObjectImmediate(camera);
            }
            if (light != null)
            {
                if (!generated.TryGetComponent<Light>(out var copy))
                    copy = Undo.AddComponent<Light>(generated);
                if (copy != null) EditorUtility.CopySerialized(light, copy);
                DestroyDependentComponent(go, "UniversalAdditionalLightData");
                Undo.DestroyObjectImmediate(light);
            }
            EditorSceneManager.MarkSceneDirty(go.scene);
        }

        static void DestroyDependentComponent(GameObject go, string typeName)
        {
            foreach (Component comp in go.GetComponents<Component>())
                if (comp != null && comp.GetType().Name == typeName)
                    Undo.DestroyObjectImmediate(comp);
        }

        static GameObject ComponentObject(GameObject parent, bool create, bool undo = false)
        {
            foreach (Transform child in parent.transform)
                if (child.TryGetComponent<LiveLinkGenerated>(out _))
                {
                    if ((child.gameObject.hideFlags & HideFlags.HideInHierarchy) == 0)
                    {
                        child.gameObject.hideFlags |= HideFlags.HideInHierarchy;
                        EditorUtility.SetDirty(child.gameObject);
                    }
                    return child.gameObject;
                }
            if (!create) return null;
            var childObject = new GameObject("__BUL_Component");
            childObject.hideFlags = HideFlags.HideInHierarchy;
            childObject.AddComponent<LiveLinkGenerated>();
            childObject.transform.SetParent(parent.transform, false);
            childObject.transform.localRotation = ComponentRotation;
            if (undo) Undo.RegisterCreatedObjectUndo(childObject, ImportUndo);
            return childObject;
        }

        public static Dictionary<string, RecordState> Capture(LiveLinkRoot root) => Capture(root, true, false);

        internal static Dictionary<string, RecordState> Capture(LiveLinkRoot root, bool registerMissing = true, bool recordUndo = false,
            Func<string, LiveLinkObject> preferredMarker = null)
        {
            var markers = Discover(root, registerMissing, recordUndo, preferredMarker);
            var result = new Dictionary<string, RecordState>(markers.Count);
            var materialCache = new Dictionary<Material, MaterialRecord>();
            foreach (var pair in markers)
                result.Add(pair.Key, CaptureObject(root, pair.Value, materialCache: materialCache));
            return result;
        }

        /// <summary>Applies a fast-path transform delta using the exact same orientation rules as full sync.</summary>
        internal static bool TryApplyLiveTransform(LiveLinkRoot root, LiveLinkObject marker, ObjectRecord incoming,
            string parentId, bool prefab, HashSet<Object> recordedUndo = null)
        {
            if (marker == null || incoming?.position == null || incoming.position.Length != 3 ||
                incoming.rotation == null || incoming.rotation.Length != 4 ||
                incoming.scale == null || incoming.scale.Length != 3)
                return false;
            Transform t = marker.transform;
            Transform scopeRoot = ActiveRoot(root);
            bool includeSelf = IncludeScopeSelf(root);
            if (includeSelf && t != scopeRoot && string.IsNullOrEmpty(parentId)) return false;

            var position = V3(incoming.position);
            var rotation = new Quaternion(incoming.rotation[0], incoming.rotation[1], incoming.rotation[2], incoming.rotation[3]).normalized;
            if (HasDirectOrientation(marker.gameObject)) rotation *= ComponentRotation;
            bool hasSyncedParent = includeSelf ? (t != scopeRoot && t.parent != null) : (t.parent != null && t.parent != scopeRoot);
            if (hasSyncedParent && !string.IsNullOrEmpty(parentId) && HasDirectOrientation(t.parent.gameObject))
            {
                Quaternion inverse = Quaternion.Inverse(ComponentRotation);
                position = RotateParentOffset(t.parent.localScale, inverse, position);
                rotation = inverse * rotation;
            }
            var scale = V3(incoming.scale);
            if (!t.localPosition.Equals(position) || !t.localRotation.Equals(rotation) || !t.localScale.Equals(scale))
            {
                RecordChange(t, prefab, recordedUndo);
                t.SetLocalPositionAndRotation(position, rotation);
                t.localScale = scale;
                EditorUtility.SetDirty(t);
                EditorSceneManager.MarkSceneDirty(root.gameObject.scene);
            }
            return true;
        }

        /// <summary>Capture one already-discovered object after an incoming delta.</summary>
        internal static RecordState CaptureObject(LiveLinkRoot root, LiveLinkObject marker, bool includeGeometry = true,
            bool includeMaterials = true, Dictionary<Material, MaterialRecord> materialCache = null)
        {
            GameObject go = marker.gameObject;
            Transform t = marker.transform;
            go.TryGetComponent<MeshFilter>(out var filter);
            SkinnedMeshRenderer skinned = filter == null ? go.GetComponent<SkinnedMeshRenderer>() : null;
            bool hasMesh = filter != null || skinned != null;
            GameObject componentObject = ComponentObject(go, false);
            Camera camera = null;
            Light light = null;
            if (componentObject != null)
            {
                componentObject.TryGetComponent(out camera);
                componentObject.TryGetComponent(out light);
            }
            bool direct = !hasMesh && HasDirectOrientation(go);
            if (direct)
            {
                go.TryGetComponent(out camera);
                go.TryGetComponent(out light);
            }
            LiveLinkObject parent = null;
            Transform scopeRoot = ActiveRoot(root);
            bool includeSelf = IncludeScopeSelf(root);
            if (includeSelf)
            {
                if (t != scopeRoot && t.parent != null) t.parent.TryGetComponent(out parent);
            }
            else if (t.parent != null && t.parent != scopeRoot) t.parent.TryGetComponent(out parent);
            bool directParent = parent != null && HasDirectOrientation(parent.gameObject);
            Vector3 position = directParent ? RotateParentOffset(t.parent.localScale, ComponentRotation, t.localPosition) : t.localPosition;
            Quaternion rotation = directParent ? ComponentRotation * t.localRotation : t.localRotation;
            if (direct) rotation *= Quaternion.Inverse(ComponentRotation);
            var record = new ObjectRecord
            {
                id = marker.id, name = go.name,
                kind = hasMesh ? "MESH" : camera != null ? "CAMERA" : light != null ? "LIGHT" : "EMPTY",
                parentId = parent != null ? parent.id : "",
                position = Vector(position), rotation = QuaternionArray(rotation), scale = Vector(t.localScale),
                visible = go.activeSelf
            };
            if (camera != null) record.camera = new CameraRecord
            {
                orthographic = camera.orthographic, fov = SanitizeFloat(camera.fieldOfView, 50f),
                orthoSize = SanitizeFloat(camera.orthographicSize, 5f), near = SanitizeFloat(camera.nearClipPlane, 0.1f), far = SanitizeFloat(camera.farClipPlane, 1000f)
            };
            if (light != null) record.light = new LightRecord
            {
                type = light.type == LightType.Directional ? "SUN" : light.type == LightType.Spot ? "SPOT" : "POINT",
                color = new[] { SanitizeFloat(light.color.r), SanitizeFloat(light.color.g), SanitizeFloat(light.color.b) },
                energy = SanitizeFloat(light.intensity * (light.type == LightType.Directional ? 1 : 100)),
                range = SanitizeFloat(light.range, 10f), spotAngle = SanitizeFloat(light.spotAngle, 45f)
            };
            string geometry = "";
            if (hasMesh)
            {
                if (includeGeometry)
                {
                    if (filter != null)
                        record.mesh = LiveLinkMeshCache.Get(filter.sharedMesh, go.name, out geometry);
                    else if (skinned.sharedMesh != null)
                    {
                        var baked = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                        try
                        {
                            skinned.BakeMesh(baked, false);
                            record.mesh = LiveLinkMeshCache.ReadTransient(baked, go.name, out geometry);
                        }
                        finally { Object.DestroyImmediate(baked); }
                    }
                    else
                        record.mesh = LiveLinkMeshCache.Get(null, go.name, out geometry);
                }
                if (includeMaterials)
                {
                    Renderer renderer = filter != null ? (Renderer)go.GetComponent<MeshRenderer>() : skinned;
                    record.materials = ExportMaterials(renderer != null ? renderer.sharedMaterials : Array.Empty<Material>(), materialCache);
                }
            }
            return new RecordState { Record = record, Geometry = geometry, Marker = marker };
        }

        static float SanitizeFloat(float value, float fallback = 0f) =>
            float.IsNaN(value) || float.IsInfinity(value) ? fallback : value;
        static Vector3 SanitizeV3(Vector3 v) => new Vector3(SanitizeFloat(v.x), SanitizeFloat(v.y), SanitizeFloat(v.z));
        static float[] Vector(Vector3 v) => new[] { SanitizeFloat(v.x), SanitizeFloat(v.y), SanitizeFloat(v.z) };

        static bool HasDirectOrientation(GameObject go) => !go.TryGetComponent<MeshFilter>(out _) &&
            (go.TryGetComponent<Camera>(out _) || go.TryGetComponent<Light>(out _));

        static bool HasNearZeroScale(Vector3 scale) =>
            Mathf.Abs(scale.x) <= 1e-6f || Mathf.Abs(scale.y) <= 1e-6f || Mathf.Abs(scale.z) <= 1e-6f;

        static Vector3 RotateParentOffset(Vector3 scale, Quaternion rotation, Vector3 offset)
        {
            if (HasNearZeroScale(scale)) return SanitizeV3(rotation * offset);
            return SanitizeV3(Vector3.Scale(rotation * Vector3.Scale(scale, offset), new Vector3(1 / scale.x, 1 / scale.y, 1 / scale.z)));
        }

        static void RecordChange(Object obj, bool undo, HashSet<Object> recorded = null)
        {
            if (!undo || obj == null) return;
            if (recorded != null && !recorded.Add(obj)) return;
            Undo.RegisterCompleteObjectUndo(obj, ImportUndo);
        }

        static void ValidateOwnership(LiveLinkRoot root, Dictionary<string, LiveLinkObject> markers,
            ObjectRecord[] incoming, HashSet<string> removals, bool prefab, Transform scopeRoot, bool includeSelf)
        {
            if (includeSelf)
            {
                if (scopeRoot.TryGetComponent<LiveLinkObject>(out var scopeMarker) && removals.Contains(scopeMarker.id))
                    throw new ArgumentException("L'objet ciblé « " + scopeRoot.name + " » ne peut pas être remplacé par des objets Blender différents. Utiliser « Envoyer Unity → Blender » d'abord, ou cibler un groupe parent.");
                foreach (ObjectRecord record in incoming)
                    if (markers.TryGetValue(record.id, out var target) && target.transform == scopeRoot && !string.IsNullOrEmpty(record.parentId))
                        throw new ArgumentException("L'objet ciblé « " + scopeRoot.name + " » ne peut pas devenir l'enfant d'un autre objet.");
            }
            if (prefab && incoming.Any(record => !markers.ContainsKey(record.id)))
            {
                var protectedIds = new HashSet<string>(root.GetComponentsInChildren<LiveLinkObject>(true)
                    .Where(marker => !markers.TryGetValue(marker.id ?? "", out var known) || known != marker)
                    .Select(marker => marker.id));
                if (incoming.Any(record => !markers.ContainsKey(record.id) && protectedIds.Contains(record.id)))
                    throw new ArgumentException("Blender référence un objet d'une branche Unity protégée.");
            }
            if (prefab)
                foreach (ObjectRecord record in incoming)
                    if (markers.TryGetValue(record.id, out var original) && HasDirectOrientation(original.gameObject) &&
                        (original.TryGetComponent<Camera>(out _) ? record.kind != "CAMERA" : record.kind != "LIGHT"))
                        throw new ArgumentException("Modifier le type du composant natif dans Unity : " + original.name);

            foreach (string id in removals)
            {
                if (!markers.TryGetValue(id, out var marker)) continue;
                if (prefab && HasDirectOrientation(marker.gameObject))
                    throw new ArgumentException("Supprimer la caméra ou la lumière native dans Unity : " + marker.name);
                foreach (Transform child in marker.transform)
                {
                    if (child.TryGetComponent<LiveLinkGenerated>(out _)) continue;
                    if (IsProtectedBranch(child, prefab) || (prefab && (!child.TryGetComponent<LiveLinkObject>(out var managed) ||
                        !markers.TryGetValue(managed.id ?? "", out var known) || known != managed)))
                        throw new ArgumentException("Suppression refusée : « " + marker.name + " » contient une branche Unity protégée.");
                }
            }
        }
        static float[] QuaternionArray(Quaternion q)
        {
            float x = SanitizeFloat(q.x), y = SanitizeFloat(q.y), z = SanitizeFloat(q.z), w = SanitizeFloat(q.w, 1f);
            if (x * x + y * y + z * z + w * w < 1e-10f) return new[] { 0f, 0f, 0f, 1f };
            return new[] { x, y, z, w };
        }
        static float[] ColorArray(Color c) => new[] { SanitizeFloat(c.r), SanitizeFloat(c.g), SanitizeFloat(c.b), SanitizeFloat(c.a, 1f) };

        static MaterialRecord[] ExportMaterials(Material[] materials, Dictionary<Material, MaterialRecord> cache)
        {
            if (materials.Length == 0) return Array.Empty<MaterialRecord>();
            var result = new MaterialRecord[materials.Length];
            for (int i = 0; i < result.Length; i++)
            {
                Material m = materials[i];
                if (m != null && cache != null && cache.TryGetValue(m, out var cached))
                {
                    result[i] = cached;
                    continue;
                }
                Color color = m == null ? Color.gray : m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : m.HasProperty("_Color") ? m.GetColor("_Color") : Color.gray;
                result[i] = new MaterialRecord
                {
                    name = m != null ? m.GetTag("BlenderUnityLive.SourceName", false, m.name) : "Material", color = ColorArray(color),
                    metallic = SanitizeFloat(m != null && m.HasProperty("_Metallic") ? m.GetFloat("_Metallic") : 0),
                    roughness = SanitizeFloat(m != null && m.HasProperty("_Smoothness") ? 1 - m.GetFloat("_Smoothness") : m != null && m.HasProperty("_Glossiness") ? 1 - m.GetFloat("_Glossiness") : .5f, .5f)
                };
                if (m != null && cache != null) cache.Add(m, result[i]);
            }
            return result;
        }

        internal sealed class ProgressiveState
        {
            const long MaxStagedBytes = 256L * 1024 * 1024;
            internal readonly Dictionary<string, LiveLinkObject> Targets = new Dictionary<string, LiveLinkObject>();
            internal readonly Dictionary<string, Mesh> Meshes = new Dictionary<string, Mesh>();
            internal readonly Dictionary<string, Material[]> Palettes = new Dictionary<string, Material[]>();
            internal readonly HashSet<string> Applied = new HashSet<string>();
            internal int Total { get; }
            internal SyncMessage PrefabLayout { get; }
            readonly Dictionary<string, ObjectRecord> stagedTargets;
            readonly Dictionary<string, MeshRecord> stagedMeshes;
            readonly Dictionary<string, MaterialRecord[]> stagedPalettes;
            long stagedBytes;

            internal ProgressiveState(int total, SyncMessage layout = null, int layoutBytes = 0)
            {
                Total = total;
                PrefabLayout = layout;
                if (layout == null) return;
                // Validate the hierarchy before replacing any contents of a linked Prefab.
                Validate(layout, new Dictionary<string, LiveLinkObject>());
                stagedTargets = (layout.objects ?? Array.Empty<ObjectRecord>()).Where(record => record.kind == "MESH").ToDictionary(record => record.id);
                stagedMeshes = new Dictionary<string, MeshRecord>();
                stagedPalettes = new Dictionary<string, MaterialRecord[]>();
                stagedBytes = layoutBytes;
            }

            internal bool HasTarget(string id) => PrefabLayout == null ? Targets.ContainsKey(id) : stagedTargets.ContainsKey(id);
            internal bool HasMesh(string id) => PrefabLayout == null ? Meshes.ContainsKey(id) : stagedMeshes.ContainsKey(id);
            internal bool HasPalette(string id) => PrefabLayout == null ? Palettes.ContainsKey(id) : stagedPalettes.ContainsKey(id);

            internal void StageBatch(ObjectRecord[] records, int wireBytes)
            {
                ApplyWork.ValidateGeometryBatch(records, this);
                long bytes = stagedBytes + wireBytes;
                foreach (var record in records)
                {
                    if (record.mesh == null) continue;
                    MeshRecord mesh = record.mesh;
                    bytes += sizeof(float) * ((long)mesh.vertices.Length + (mesh.normals?.Length ?? 0) + (mesh.uv?.Length ?? 0));
                    foreach (SubmeshRecord submesh in mesh.submeshes ?? Array.Empty<SubmeshRecord>())
                        bytes += sizeof(int) * (long)submesh.triangles.Length;
                }
                if (bytes > MaxStagedBytes) throw new ArgumentException("Import du prefab trop volumineux : réduire la géométrie Blender.");
                stagedBytes = bytes;
                foreach (var record in records)
                {
                    if (record.mesh != null) stagedMeshes.Add(record.meshRef, record.mesh);
                    if (record.materials != null) stagedPalettes.Add(record.materialRef, record.materials);
                    ObjectRecord target = stagedTargets[record.id];
                    target.meshRef = record.meshRef;
                    target.mesh = stagedMeshes[record.meshRef];
                    target.materialRef = record.materialRef;
                    target.materials = stagedPalettes[record.materialRef];
                    Applied.Add(record.id);
                }
            }
        }

        internal sealed class ApplyWork : IDisposable
        {
            const int OperationsPerTick = 96;
            const double BudgetMilliseconds = 10;
            readonly IEnumerator<int> operations;
            readonly LiveLinkAssetStore.ContainerHandle container;
            readonly LiveLinkRoot root;
            readonly Transform scopeRoot;
            readonly bool includeSelf;
            readonly bool prefab;
            readonly Action<ObjectRecord, LiveLinkObject> applied;
            readonly Action beginAssetBatch;
            readonly Action markSceneChanged;
            readonly List<Object> createdSubAssets = new List<Object>();
            readonly Action<Object> recordCreatedSubAsset;
            readonly HashSet<Object> recordedUndo;
            readonly bool useExternalUndoGroup;
            readonly Action<Transform> beforeTransformChange;
            AssetDatabase.AssetEditingScope assetBatch;
            bool sceneChanged;
            internal int Total { get; }
            internal int Applied { get; private set; }

            internal ApplyWork(LiveLinkRoot root, SyncMessage message, Action<ObjectRecord, LiveLinkObject> applied,
                ProgressiveState progressive, Dictionary<string, LiveLinkObject> markers, bool transformOnly,
                HashSet<Object> externalRecordedUndo = null, Action<Transform> beforeTransformChange = null)
            {
                this.root = root;
                scopeRoot = ActiveRoot(root);
                includeSelf = IncludeScopeSelf(root);
                prefab = PrefabStageUtility.GetPrefabStage(root.gameObject) != null;
                useExternalUndoGroup = prefab && externalRecordedUndo != null;
                recordedUndo = prefab ? (externalRecordedUndo ?? new HashSet<Object>()) : null;
                this.beforeTransformChange = beforeTransformChange;
                this.applied = applied;
                beginAssetBatch = BeginAssetBatch;
                markSceneChanged = MarkSceneChanged;
                recordCreatedSubAsset = createdSubAssets.Add;
                LiveLinkAssetStore.ProtectUsedSubAssets(root);
                if (message.phase == "geometry")
                {
                    if (progressive == null) throw new ArgumentException("Hiérarchie progressive absente.");
                    var geometry = message.objects ?? Array.Empty<ObjectRecord>();
                    ValidateGeometryBatch(geometry, progressive);
                    container = LiveLinkAssetStore.EnsureContainer(root);
                    Total = geometry.Length;
                    operations = UpdateGeometry(geometry, progressive).GetEnumerator();
                    return;
                }
                markers ??= Discover(root, registerMissing: !prefab);
                Validate(message, markers, scopeRoot, includeSelf);
                var incoming = message.objects ?? Array.Empty<ObjectRecord>();
                var removals = new HashSet<string>(message.deleted ?? Array.Empty<string>());
                if (message.full)
                {
                    var retained = new HashSet<string>(incoming.Select(x => x.id));
                    foreach (string id in markers.Keys)
                        if (!retained.Contains(id)) removals.Add(id);
                }
                ValidateOwnership(root, markers, incoming, removals, prefab, scopeRoot, includeSelf);
                if (incoming.Any(record => record.kind == "MESH" && (record.mesh != null || record.materials?.Length > 0)))
                    container = LiveLinkAssetStore.EnsureContainer(root);
                Total = incoming.Length + removals.Count;
                operations = UpdateScene(markers, incoming, removals, transformOnly).GetEnumerator();
            }

            IEnumerable<int> UpdateGeometry(ObjectRecord[] records, ProgressiveState state)
            {
                foreach (var record in records)
                {
                    if (root == null || scopeRoot == null || !state.Targets.TryGetValue(record.id, out var marker) ||
                        marker == null || !marker.transform.IsChildOf(scopeRoot) ||
                        !marker.TryGetComponent<MeshFilter>(out var filter) || !marker.TryGetComponent<MeshRenderer>(out var renderer))
                        throw new InvalidOperationException("Un objet Unity a changé pendant l'import. Reprendre depuis la hiérarchie Blender.");
                    if (!state.Meshes.TryGetValue(record.meshRef, out Mesh mesh))
                    {
                        mesh = ImportMesh(container, record.meshRef, record.mesh, beginAssetBatch, shared: true, onSubAssetCreated: recordCreatedSubAsset, displayName: marker.name);
                        state.Meshes.Add(record.meshRef, mesh);
                    }
                    if (!state.Palettes.TryGetValue(record.materialRef, out var materials))
                    {
                        materials = ImportMaterials(container, record.materialRef, record.materials, beginAssetBatch, shared: true, onSubAssetCreated: recordCreatedSubAsset);
                        state.Palettes.Add(record.materialRef, materials);
                    }
                    ApplyMeshReferences(filter, renderer, mesh, materials, markSceneChanged, false, container: container);
                    record.kind = "MESH";
                    record.fields = new[] { "mesh", "materials" };
                    applied?.Invoke(record, marker);
                    state.Applied.Add(record.id);
                    Applied++;
                    yield return 0;
                }
            }

            internal static void ValidateGeometryBatch(ObjectRecord[] records, ProgressiveState state)
            {
                if (records.Length == 0 || records.Length > 384) throw new ArgumentException("Lot de géométrie invalide.");
                var definitions = new HashSet<string>();
                var palettes = new HashSet<string>();
                var unique = new HashSet<string>();
                foreach (var record in records)
                {
                    if (record == null || string.IsNullOrEmpty(record.id) || !state.HasTarget(record.id) ||
                        state.Applied.Contains(record.id) || !unique.Add(record.id) || !Guid.TryParseExact(record.meshRef, "N", out _) ||
                        !Guid.TryParseExact(record.materialRef, "N", out _))
                        throw new ArgumentException("Référence de géométrie invalide.");
                    if (record.mesh != null)
                    {
                        ValidateMesh(record.mesh);
                        if (state.HasMesh(record.meshRef) || !definitions.Add(record.meshRef))
                            throw new ArgumentException("Définition de maillage dupliquée.");
                    }
                    if (!definitions.Contains(record.meshRef) && !state.HasMesh(record.meshRef))
                        throw new ArgumentException("Maillage partagé introuvable.");
                    ValidateMaterials(record.materials);
                    if (record.materials != null && (state.HasPalette(record.materialRef) || !palettes.Add(record.materialRef)))
                        throw new ArgumentException("Définition de matériaux dupliquée.");
                    if (!palettes.Contains(record.materialRef) && !state.HasPalette(record.materialRef))
                        throw new ArgumentException("Matériaux partagés introuvables.");
                }
            }

            internal bool Step()
            {
                // A complete Prefab edit occupies a single editor update so native saving cannot observe a partial batch.
                if (prefab)
                {
                    if (useExternalUndoGroup)
                    {
                        AdvanceOperations(int.MaxValue, double.PositiveInfinity);
                        return true;
                    }
                    Undo.IncrementCurrentGroup();
                    int group = Undo.GetCurrentGroup();
                    Undo.SetCurrentGroupName(ImportUndo);
                    try
                    {
                        AdvanceOperations(int.MaxValue, double.PositiveInfinity);
                        Undo.CollapseUndoOperations(group);
                        return true;
                    }
                    catch
                    {
                        Undo.RevertAllDownToGroup(group);
                        if (container != null && createdSubAssets.Count > 0)
                        {
                            foreach (Object sub in createdSubAssets)
                                LiveLinkAssetStore.RemoveSubAsset(container, sub);
                            LiveLinkAssetStore.MarkDirty(container);
                        }
                        throw;
                    }
                    finally { Undo.IncrementCurrentGroup(); }
                }
                return AdvanceOperations(OperationsPerTick, BudgetMilliseconds);
            }

            bool AdvanceOperations(int maxOperations, double maxMilliseconds)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    for (int i = 0; i < maxOperations; i++)
                    {
                        if (!operations.MoveNext()) return true;
                        if (elapsed.Elapsed.TotalMilliseconds >= maxMilliseconds) break;
                    }
                    return false;
                }
                finally
                {
                    var batch = assetBatch;
                    assetBatch = null;
                    if (batch != null) LiveLinkMeshCache.SuppressContainerImport(container?.AssetPath);
                    batch?.Dispose();
                }
            }

            void BeginAssetBatch() => assetBatch ??= new AssetDatabase.AssetEditingScope();

            void MarkSceneChanged()
            {
                if (sceneChanged) return;
                sceneChanged = true;
                EditorSceneManager.MarkSceneDirty(root.gameObject.scene);
            }

            IEnumerable<int> UpdateScene(Dictionary<string, LiveLinkObject> markers, ObjectRecord[] incoming,
                HashSet<string> removals, bool transformOnly)
            {
                void Reparent(Transform child, Transform parent, bool keepWorld)
                {
                    if (!prefab) { child.SetParent(parent, keepWorld); return; }
                    if (keepWorld) { Undo.SetTransformParent(child, parent, ImportUndo); return; }
                    Vector3 localPos = child.localPosition;
                    Quaternion localRotation = child.localRotation;
                    Vector3 localScale = child.localScale;
                    Undo.SetTransformParent(child, parent, ImportUndo);
                    child.SetLocalPositionAndRotation(localPos, localRotation);
                    child.localScale = localScale;
                }

                if (root == null || scopeRoot == null)
                    throw new InvalidOperationException("La racine liée a été supprimée pendant l'import.");

                // Detach survivors so destruction of a parent cannot remove them.
                if (removals.Count != 0)
                    foreach (var pair in markers)
                    {
                        if (pair.Value == null) continue;
                        Transform child = pair.Value.transform;
                        if (includeSelf && child == scopeRoot) continue;
                        if (!removals.Contains(pair.Key) && child.parent != null && child.parent != scopeRoot)
                        {
                            var parent = child.parent.GetComponent<LiveLinkObject>();
                            if (parent != null && removals.Contains(parent.id))
                            {
                                MarkSceneChanged();
                                Reparent(child, scopeRoot, true);
                            }
                        }
                        yield return 0;
                    }
                HashSet<string> reparent = null;
                if (!transformOnly)
                {
                    reparent = new HashSet<string>();
                    foreach (ObjectRecord record in incoming)
                    {
                        if (!markers.TryGetValue(record.id, out var marker))
                        {
                            MarkSceneChanged();
                            var go = new GameObject(record.name);
                            go.transform.SetParent(scopeRoot, false);
                            marker = go.AddComponent<LiveLinkObject>();
                            marker.id = record.id;
                            if (prefab) Undo.RegisterCreatedObjectUndo(go, ImportUndo);
                            markers.Add(record.id, marker);
                        }
                        else if (ParentId(marker) != (record.parentId ?? ""))
                        {
                            MarkSceneChanged();
                            // Break old links before adding new links, including parent/child reversals.
                            Reparent(marker.transform, scopeRoot, false);
                        }
                        if (!string.IsNullOrEmpty(record.parentId) && ParentId(marker) != record.parentId)
                            reparent.Add(record.id);
                        yield return 0;
                    }
                }
                Dictionary<string, Mesh> sharedMeshes = null;
                Dictionary<string, Material[]> sharedMaterials = null;
                Dictionary<string, ObjectRecord> incomingParents = null;
                foreach (ObjectRecord record in incoming)
                {
                    if (root == null || scopeRoot == null)
                        throw new InvalidOperationException("La racine liée a été supprimée pendant l'import.");
                    if (!markers.TryGetValue(record.id, out var marker) || marker == null)
                    {
                        Applied++;
                        yield return 0;
                        continue;
                    }
                    Transform t = marker.transform;
                    if (reparent?.Contains(record.id) == true)
                    {
                        MarkSceneChanged();
                        Transform targetParent = string.IsNullOrEmpty(record.parentId) ||
                            !markers.TryGetValue(record.parentId, out var parentMarker) || parentMarker == null
                            ? scopeRoot : parentMarker.transform;
                        Reparent(t, targetParent, false);
                    }
                    var position = V3(record.position);
                    var rotation = new Quaternion(record.rotation[0], record.rotation[1], record.rotation[2], record.rotation[3]).normalized;
                    if (HasDirectOrientation(marker.gameObject)) rotation *= ComponentRotation;
                    bool hasSyncedParent = includeSelf ? (t != scopeRoot && t.parent != null) : (t.parent != null && t.parent != scopeRoot);
                    if (hasSyncedParent && !string.IsNullOrEmpty(record.parentId) && HasDirectOrientation(t.parent.gameObject))
                    {
                        Quaternion inverse = Quaternion.Inverse(ComponentRotation);
                        incomingParents ??= incoming.ToDictionary(item => item.id);
                        Vector3 parentScale = incomingParents.TryGetValue(record.parentId ?? "", out var parentRecord)
                            ? V3(parentRecord.scale) : t.parent.localScale;
                        position = RotateParentOffset(parentScale, inverse, position);
                        rotation = inverse * rotation;
                    }
                    var scale = V3(record.scale);
                    if (includeSelf && t != scopeRoot && string.IsNullOrEmpty(record.parentId))
                    {
                        MarkSceneChanged();
                        beforeTransformChange?.Invoke(t);
                        RecordChange(t, prefab, recordedUndo);
                        if (HasNearZeroScale(scopeRoot.localScale))
                        {
                            t.SetLocalPositionAndRotation(position, rotation);
                            t.localScale = scale;
                        }
                        else
                        {
                            Reparent(t, scopeRoot.parent, false);
                            t.SetLocalPositionAndRotation(position, rotation);
                            t.localScale = scale;
                            Reparent(t, scopeRoot, true);
                        }
                        EditorUtility.SetDirty(t);
                    }
                    else if (!t.localPosition.Equals(position) || !t.localRotation.Equals(rotation) || !t.localScale.Equals(scale))
                    {
                        MarkSceneChanged();
                        beforeTransformChange?.Invoke(t);
                        RecordChange(t, prefab, recordedUndo);
                        t.SetLocalPositionAndRotation(position, rotation);
                        t.localScale = scale;
                        EditorUtility.SetDirty(t);
                    }
                    if (!transformOnly)
                    {
                        var go = marker.gameObject;
                        if (go.name != record.name)
                        {
                            MarkSceneChanged();
                            RecordChange(go, prefab, recordedUndo);
                            go.name = record.name;
                            EditorUtility.SetDirty(go);
                        }
                        if (record.meshRef != null) sharedMeshes ??= new Dictionary<string, Mesh>();
                        if (record.materialRef != null) sharedMaterials ??= new Dictionary<string, Material[]>();
                        ApplyComponents(marker, record, container, beginAssetBatch, markSceneChanged, prefab, sharedMeshes, sharedMaterials, recordCreatedSubAsset, recordedUndo);
                        if (go.activeSelf != record.visible)
                        {
                            MarkSceneChanged();
                            RecordChange(go, prefab, recordedUndo);
                            go.SetActive(record.visible);
                            EditorUtility.SetDirty(go);
                        }
                    }
                    applied?.Invoke(record, marker);
                    Applied++;
                    yield return 0;
                }
                foreach (string id in removals)
                {
                    if (markers.TryGetValue(id, out var marker) && marker != null)
                    {
                        MarkSceneChanged();
                        if (prefab) Undo.DestroyObjectImmediate(marker.gameObject);
                        else Object.DestroyImmediate(marker.gameObject);
                    }
                    Applied++;
                    yield return 0;
                }
            }

            string ParentId(LiveLinkObject marker)
            {
                if (includeSelf && marker.transform == scopeRoot) return "";
                Transform parent = marker.transform.parent;
                if (parent == null || (!includeSelf && parent == scopeRoot)) return "";
                return parent.TryGetComponent<LiveLinkObject>(out var linked) ? linked.id : "";
            }

            public void Dispose() => operations.Dispose();
        }

        static Vector3 V3(float[] a) => new Vector3(a[0], a[1], a[2]);
        static Color Col(float[] a) => new Color(a[0], a[1], a[2], a.Length > 3 ? a[3] : 1);

        static void ApplyComponents(LiveLinkObject marker, ObjectRecord record, LiveLinkAssetStore.ContainerHandle container,
            Action beginAssetBatch, Action markChanged, bool undo, Dictionary<string, Mesh> sharedMeshes,
            Dictionary<string, Material[]> sharedMaterials, Action<Object> onSubAssetCreated = null, HashSet<Object> recordedUndo = null)
        {
            GameObject go = marker.gameObject;
            if (record.kind != "MESH")
            {
                RemoveComponent<MeshFilter>(go, markChanged, undo);
                RemoveComponent<MeshRenderer>(go, markChanged, undo);
            }
            GameObject componentObject = ComponentObject(go, false);
            if (componentObject != null)
            {
                if (record.kind != "CAMERA") RemoveComponent<Camera>(componentObject, markChanged, undo);
                if (record.kind != "LIGHT") RemoveComponent<Light>(componentObject, markChanged, undo);
            }
            if (record.kind == "MESH")
            {
                MeshFilter filter = go.GetComponent<MeshFilter>();
                if (filter == null) { markChanged(); filter = AddComponent<MeshFilter>(go, undo); }
                MeshRenderer renderer = go.GetComponent<MeshRenderer>();
                if (renderer == null) { markChanged(); renderer = AddComponent<MeshRenderer>(go, undo); }
                Mesh mesh = null;
                if (record.meshRef == null || !sharedMeshes.TryGetValue(record.meshRef, out mesh))
                {
                    if (record.mesh != null)
                    {
                        mesh = ImportMesh(container, record.meshRef ?? record.id, record.mesh, beginAssetBatch, record.meshRef != null, undo, onSubAssetCreated, recordedUndo, record.name);
                        if (record.meshRef != null) sharedMeshes.Add(record.meshRef, mesh);
                    }
                }
                Material[] materials = null;
                if (record.materialRef == null || !sharedMaterials.TryGetValue(record.materialRef, out materials))
                {
                    if (record.materials != null)
                    {
                        materials = ImportMaterials(container, record.materialRef ?? record.id, record.materials, beginAssetBatch, record.materialRef != null, undo, onSubAssetCreated, recordedUndo);
                        if (record.materialRef != null) sharedMaterials.Add(record.materialRef, materials);
                    }
                }
                ApplyMeshReferences(filter, renderer, mesh, materials, markChanged, undo, recordedUndo, container);
            }
            else if (record.kind == "CAMERA")
            {
                if (!go.TryGetComponent(out Camera camera))
                {
                    GameObject target = ComponentObject(go, true, undo);
                    camera = target.GetComponent<Camera>();
                    if (camera == null) { markChanged(); camera = AddComponent<Camera>(target, undo); }
                }
                if (record.camera != null && (camera.orthographic != record.camera.orthographic || camera.fieldOfView != record.camera.fov ||
                    camera.orthographicSize != record.camera.orthoSize || camera.nearClipPlane != record.camera.near || camera.farClipPlane != record.camera.far))
                {
                    markChanged();
                    RecordChange(camera, undo, recordedUndo);
                    camera.orthographic = record.camera.orthographic;
                    camera.fieldOfView = record.camera.fov;
                    camera.orthographicSize = record.camera.orthoSize;
                    camera.nearClipPlane = record.camera.near;
                    camera.farClipPlane = record.camera.far;
                    EditorUtility.SetDirty(camera);
                }
            }
            else if (record.kind == "LIGHT")
            {
                if (!go.TryGetComponent(out Light light))
                {
                    GameObject target = ComponentObject(go, true, undo);
                    light = target.GetComponent<Light>();
                    if (light == null) { markChanged(); light = AddComponent<Light>(target, undo); }
                }
                if (record.light == null) return;
                LightType type = record.light.type == "SUN" ? LightType.Directional : record.light.type == "SPOT" ? LightType.Spot : LightType.Point;
                Color color = Col(record.light.color);
                float intensity = record.light.energy / (type == LightType.Directional ? 1 : 100);
                if (light.type != type || !light.color.Equals(color) || light.intensity != intensity ||
                    light.range != record.light.range || light.spotAngle != record.light.spotAngle)
                {
                    markChanged();
                    RecordChange(light, undo, recordedUndo);
                    light.type = type;
                    light.color = color;
                    light.intensity = intensity;
                    light.range = record.light.range;
                    light.spotAngle = record.light.spotAngle;
                    EditorUtility.SetDirty(light);
                }
            }
        }

        static bool IsManagedMaterial(LiveLinkAssetStore.ContainerHandle container, Material mat)
        {
            if (mat == null) return true;
            string path = AssetDatabase.GetAssetPath(mat);
            if (string.IsNullOrEmpty(path)) return false;
            if (container != null && string.Equals(path, container.AssetPath, StringComparison.OrdinalIgnoreCase))
                return true;
            return path.StartsWith(DataFolder + "/", StringComparison.OrdinalIgnoreCase);
        }

        static void ApplyMeshReferences(MeshFilter filter, MeshRenderer renderer, Mesh mesh, Material[] materials, Action markChanged, bool undo, HashSet<Object> recordedUndo = null, LiveLinkAssetStore.ContainerHandle container = null)
        {
            if (mesh != null && filter.sharedMesh != mesh)
            {
                markChanged();
                RecordChange(filter, undo, recordedUndo);
                filter.sharedMesh = mesh;
                EditorUtility.SetDirty(filter);
            }
            if (materials == null) return;
            Material[] existing = renderer.sharedMaterials;
            Material[] resolved = null;
            for (int i = 0; i < materials.Length; i++)
            {
                Material current = i < existing.Length ? existing[i] : null;
                Material incoming = materials[i];
                if (current != null && !IsManagedMaterial(container, current) && AssetDatabase.Contains(current) &&
                    IsManagedMaterial(container, incoming))
                {
                    if (resolved == null)
                    {
                        resolved = new Material[materials.Length];
                        Array.Copy(materials, resolved, materials.Length);
                    }
                    resolved[i] = current;
                }
            }
            Material[] finalMaterials = resolved ?? materials;
            if (existing.SequenceEqual(finalMaterials)) return;
            markChanged();
            RecordChange(renderer, undo, recordedUndo);
            renderer.sharedMaterials = finalMaterials;
            EditorUtility.SetDirty(renderer);
        }

        static T AddComponent<T>(GameObject go, bool undo) where T : Component =>
            undo ? Undo.AddComponent<T>(go) : go.AddComponent<T>();

        static void RemoveComponent<T>(GameObject go, Action markChanged, bool undo) where T : Component
        {
            if (!go.TryGetComponent<T>(out var component)) return;
            markChanged();
            if (undo) Undo.DestroyObjectImmediate(component);
            else Object.DestroyImmediate(component);
        }

        static Mesh ImportMesh(LiveLinkAssetStore.ContainerHandle container, string id, MeshRecord record,
            Action beginAssetBatch, bool shared = false, bool undo = false, Action<Object> onSubAssetCreated = null, HashSet<Object> recordedUndo = null, string displayName = null)
        {
            string key = Guid.Parse(id).ToString("N") + (shared ? "_shared_mesh" : "_mesh");
            string targetName = string.IsNullOrWhiteSpace(displayName) ? "Mesh" : displayName;
            Mesh mesh = LiveLinkAssetStore.FindMesh(container, key);
            bool create = mesh == null;
            if (!create && LiveLinkMeshCache.ReuseIfUnchanged(mesh, record))
            {
                if (!string.IsNullOrWhiteSpace(displayName) && mesh.name != targetName)
                {
                    RecordChange(mesh, undo, recordedUndo);
                    mesh.name = targetName;
                    LiveLinkAssetStore.MarkDirty(container, mesh);
                }
                return mesh;
            }
            if (create) mesh = new Mesh { name = targetName };
            else
            {
                RecordChange(mesh, undo, recordedUndo);
                if (!string.IsNullOrWhiteSpace(displayName) && mesh.name != targetName) mesh.name = targetName;
            }
            mesh.Clear();
            int count = record.vertices.Length / 3;
            mesh.indexFormat = count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            var vertices = new Vector3[count];
            for (int i = 0; i < count; i++) vertices[i] = new Vector3(record.vertices[i * 3], record.vertices[i * 3 + 1], record.vertices[i * 3 + 2]);
            mesh.vertices = vertices;
            if (record.normals != null && record.normals.Length == record.vertices.Length)
            {
                var normals = new Vector3[count];
                for (int i = 0; i < count; i++) normals[i] = new Vector3(record.normals[i * 3], record.normals[i * 3 + 1], record.normals[i * 3 + 2]);
                mesh.normals = normals;
            }
            if (record.uv != null && record.uv.Length == count * 2)
            {
                var uv = new Vector2[count];
                for (int i = 0; i < count; i++) uv[i] = new Vector2(record.uv[i * 2], record.uv[i * 2 + 1]);
                mesh.uv = uv;
            }
            mesh.subMeshCount = record.submeshes?.Length ?? 0;
            for (int i = 0; i < mesh.subMeshCount; i++) mesh.SetTriangles(record.submeshes[i].triangles, i, false);
            if (record.normals == null || record.normals.Length == 0) mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            if (record.uv != null && record.uv.Length > 0 && mesh.subMeshCount > 0) mesh.RecalculateTangents();
            if (create)
            {
                LiveLinkAssetStore.AddMesh(container, key, mesh, beginAssetBatch);
                onSubAssetCreated?.Invoke(mesh);
            }
            else
                LiveLinkAssetStore.MarkDirty(container, mesh);
            LiveLinkMeshCache.PrimeFromImport(mesh, record);
            return mesh;
        }

        static Material[] ImportMaterials(LiveLinkAssetStore.ContainerHandle container, string id, MaterialRecord[] records,
            Action beginAssetBatch, bool shared = false, bool undo = false, Action<Object> onSubAssetCreated = null, HashSet<Object> recordedUndo = null)
        {
            var result = new Material[records.Length];
            if (records.Length == 0) return result;
            Shader shader = null;
            string keyPrefix = Guid.Parse(id).ToString("N") + (shared ? "_shared_material_" : "_material_");
            for (int i = 0; i < records.Length; i++)
            {
                MaterialRecord record = records[i];
                Material projectMaterial = LiveLinkAssetStore.FindProjectMaterialByName(record.name);
                if (projectMaterial != null)
                {
                    result[i] = projectMaterial;
                    continue;
                }
                string key = keyPrefix + i;
                string sourceName = string.IsNullOrWhiteSpace(record.name) ? "Material" : record.name;
                Material material = LiveLinkAssetStore.FindMaterial(container, key);
                bool create = material == null;
                if (create)
                {
                    if (shader == null) shader = ImportShader();
                    material = new Material(shader) { name = sourceName };
                }
                else RecordChange(material, undo, recordedUndo);
                bool changed = material.name != sourceName;
                if (changed) material.name = sourceName;
                if (material.GetTag("BlenderUnityLive.SourceName", false, "") != sourceName)
                {
                    material.SetOverrideTag("BlenderUnityLive.SourceName", sourceName);
                    changed = true;
                }
                Color color = Col(record.color);
                changed |= SetColorIfChanged(material, "_BaseColor", color);
                changed |= SetColorIfChanged(material, "_Color", color);
                changed |= SetFloatIfChanged(material, "_Metallic", record.metallic);
                changed |= SetFloatIfChanged(material, "_Smoothness", 1 - record.roughness);
                changed |= SetFloatIfChanged(material, "_Glossiness", 1 - record.roughness);
                if (create)
                {
                    LiveLinkAssetStore.AddMaterial(container, key, material, beginAssetBatch);
                    onSubAssetCreated?.Invoke(material);
                }
                else if (changed)
                    LiveLinkAssetStore.MarkDirty(container, material);
                result[i] = material;
            }
            return result;
        }

        static Shader ImportShader()
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            string name = pipeline != null ? pipeline.GetType().Name : "";
            Shader shader = name.Contains("HDRenderPipeline") ? Shader.Find("HDRP/Lit")
                : name.Length > 0 ? Shader.Find("Universal Render Pipeline/Lit") : Shader.Find("Standard");
            if (shader == null) shader = Shader.Find("Standard");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            if (shader == null) shader = Shader.Find("Hidden/InternalErrorShader");
            if (shader == null) throw new InvalidOperationException("Aucun shader par défaut disponible pour créer le matériau.");
            return shader;
        }

        static bool SetColorIfChanged(Material material, string property, Color value)
        {
            if (!material.HasProperty(property) || material.GetColor(property).Equals(value)) return false;
            material.SetColor(property, value);
            return true;
        }

        static bool SetFloatIfChanged(Material material, string property, float value)
        {
            if (!material.HasProperty(property) || material.GetFloat(property) == value) return false;
            material.SetFloat(property, value);
            return true;
        }

        public static void SaveAssets() => LiveLinkAssetStore.SaveDirty();

        static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && Math.Abs(value) <= 1e12f;

        internal static bool SnapshotObjectMatches(ObjectRecord record, RecordState state, Dictionary<MeshRecord, string> geometry)
        {
            static bool Near(float a, float b) => Math.Abs(a - b) <= 0.00001f;
            static bool NearArray(float[] a, float[] b, float sign = 1) => ReferenceEquals(a, b) ||
                (a != null && b != null && a.Length == b.Length && a.Zip(b, (x, y) => Near(x, sign * y)).All(value => value));

            ObjectRecord saved = state.Record;
            if (record.name != saved.name || record.kind != saved.kind || (record.parentId ?? "") != saved.parentId ||
                record.visible != saved.visible || !NearArray(record.position, saved.position) || !NearArray(record.scale, saved.scale) ||
                (!NearArray(record.rotation, saved.rotation) && !NearArray(record.rotation, saved.rotation, -1))) return false;
            if (record.kind == "CAMERA")
                return record.camera != null && saved.camera != null && record.camera.orthographic == saved.camera.orthographic &&
                    Near(record.camera.fov, saved.camera.fov) && Near(record.camera.orthoSize, saved.camera.orthoSize) &&
                    Near(record.camera.near, saved.camera.near) && Near(record.camera.far, saved.camera.far);
            if (record.kind == "LIGHT")
                return record.light != null && saved.light != null && record.light.type == saved.light.type &&
                    NearArray(record.light.color, saved.light.color) && Near(record.light.energy, saved.light.energy) &&
                    Near(record.light.range, saved.light.range) && Near(record.light.spotAngle, saved.light.spotAngle);
            if (record.kind != "MESH") return true;
            MeshRecord mesh = record.mesh;
            if (mesh == null) return false;
            if (!geometry.TryGetValue(mesh, out string fingerprint))
            {
                fingerprint = LiveLinkMeshCache.Fingerprint(new MeshRecord
                {
                    vertices = mesh.vertices, normals = mesh.normals ?? Array.Empty<float>(),
                    uv = mesh.uv ?? Array.Empty<float>(), submeshes = mesh.submeshes ?? Array.Empty<SubmeshRecord>()
                });
                geometry.Add(mesh, fingerprint);
            }
            if (fingerprint != state.Geometry) return false;
            if (record.materials == null || saved.materials == null || record.materials.Length != saved.materials.Length) return false;
            for (int i = 0; i < record.materials.Length; i++)
            {
                MaterialRecord a = record.materials[i], b = saved.materials[i];
                if (a.name != b.name || !NearArray(a.color, b.color) || !Near(a.metallic, b.metallic) || !Near(a.roughness, b.roughness)) return false;
            }
            return true;
        }
        static void Floats(float[] array, int expected, string field, bool optional = false)
        {
            if (optional && (array == null || array.Length == 0)) return;
            if (array == null || (expected >= 0 && array.Length != expected) || array.Any(v => !Finite(v)))
                throw new ArgumentException("Données invalides : " + field);
        }

        public static void Validate(SyncMessage message, Dictionary<string, LiveLinkObject> existing) =>
            Validate(message, existing, null, false);

        internal static void Validate(SyncMessage message, Dictionary<string, LiveLinkObject> existing, Transform scopeRoot, bool includeSelf = false)
        {
            if (message == null || message.protocol != 1 || message.type != "sync") throw new ArgumentException("Protocole incompatible.");
            ObjectRecord[] records = message.objects ?? Array.Empty<ObjectRecord>();
            if (records.Length > 100000) throw new ArgumentException("Trop d'objets.");

            string ParentId(LiveLinkObject marker)
            {
                Transform t = marker.transform;
                if (includeSelf && t == scopeRoot) return "";
                Transform parentTransform = t.parent;
                if (parentTransform == null || (!includeSelf && parentTransform == scopeRoot)) return "";
                return parentTransform.TryGetComponent<LiveLinkObject>(out var parent) ? parent.id : "";
            }

            // Position, rotation and scale packets keep the same parent. Validate the payload without rebuilding the entire graph.
            bool hierarchyChanged = message.full || (message.deleted?.Length ?? 0) != 0 ||
                records.Any(record => record?.id == null || !existing.TryGetValue(record.id, out var marker) ||
                    ParentId(marker) != (record.parentId ?? "") ||
                    (!string.IsNullOrEmpty(record.parentId) && !existing.ContainsKey(record.parentId)));
            var parents = hierarchyChanged ? new Dictionary<string, string>() : null;
            if (hierarchyChanged && !message.full)
                foreach (var pair in existing)
                    parents[pair.Key] = ParentId(pair.Value);
            var received = new HashSet<string>();
            HashSet<MeshRecord> validatedMeshes = null;
            HashSet<MaterialRecord[]> validatedPalettes = null;
            var deleted = new HashSet<string>();
            foreach (string id in message.deleted ?? Array.Empty<string>())
            {
                if (!Guid.TryParse(id, out _)) throw new ArgumentException("Identifiant de suppression invalide.");
                deleted.Add(id);
                parents.Remove(id);
            }
            foreach (ObjectRecord record in records)
            {
                if (record == null || !Guid.TryParse(record.id, out _) || !received.Add(record.id)) throw new ArgumentException("Identifiant objet invalide ou dupliqué.");
                if (deleted.Contains(record.id)) throw new ArgumentException("Un même objet ne peut pas être mis à jour et supprimé.");
                if (record.name == null || record.name.Length > 1024) throw new ArgumentException("Nom invalide.");
                if (record.kind != "MESH" && record.kind != "EMPTY" && record.kind != "CAMERA" && record.kind != "LIGHT") throw new ArgumentException("Type objet non pris en charge.");
                Floats(record.position, 3, "position"); Floats(record.rotation, 4, "rotation"); Floats(record.scale, 3, "scale");
                if (record.rotation.Sum(v => v * v) < 1e-10f) throw new ArgumentException("Quaternion nul.");
                if (record.kind == "MESH" && message.phase != "layout" && (!existing.ContainsKey(record.id) || message.full) && record.mesh == null) throw new ArgumentException("Maillage manquant à la création.");
                if (hierarchyChanged) parents[record.id] = record.parentId ?? "";
                if (record.kind == "MESH" && record.mesh != null && (validatedMeshes ??= new HashSet<MeshRecord>()).Add(record.mesh)) ValidateMesh(record.mesh);
                if (record.kind == "MESH" && record.materials != null && (validatedPalettes ??= new HashSet<MaterialRecord[]>()).Add(record.materials)) ValidateMaterials(record.materials);
                if (record.kind == "LIGHT" && record.light != null)
                {
                    Floats(record.light.color, -1, "light.color");
                    if (record.light.color.Length < 3 || record.light.color.Length > 4 || !Finite(record.light.energy) || record.light.energy < 0 || !Finite(record.light.range) || record.light.range <= 0 || !Finite(record.light.spotAngle)) throw new ArgumentException("Lumière invalide.");
                }
                if (record.kind == "CAMERA" && record.camera != null && (!Finite(record.camera.fov) || record.camera.fov <= 0 || record.camera.fov >= 180 || !Finite(record.camera.orthoSize) || record.camera.orthoSize <= 0 || !Finite(record.camera.near) || record.camera.near <= 0 || !Finite(record.camera.far) || record.camera.far <= record.camera.near)) throw new ArgumentException("Caméra invalide.");
            }
            if (!hierarchyChanged) return;
            // Existing children of a deleted parent are detached by Apply.
            foreach (string id in parents.Keys.ToArray())
                if (!string.IsNullOrEmpty(parents[id]) && !parents.ContainsKey(parents[id]))
                {
                    if (received.Contains(id)) throw new ArgumentException("Parent introuvable : " + parents[id]);
                    parents[id] = "";
                }
            var complete = new HashSet<string>();
            var chain = new HashSet<string>();
            foreach (string id in parents.Keys)
            {
                if (complete.Contains(id)) continue;
                chain.Clear();
                string cursor = id;
                while (!string.IsNullOrEmpty(cursor) && !complete.Contains(cursor))
                {
                    if (!chain.Add(cursor)) throw new ArgumentException("Cycle dans la hiérarchie.");
                    cursor = parents[cursor];
                }
                complete.UnionWith(chain);
            }
        }

        static void ValidateMesh(MeshRecord mesh)
        {
            Floats(mesh.vertices, -1, "vertices");
            if (mesh.vertices.Length % 3 != 0 || mesh.vertices.Length > 6000000) throw new ArgumentException("Nombre de sommets invalide.");
            int count = mesh.vertices.Length / 3;
            Floats(mesh.normals, mesh.vertices.Length, "normals", true);
            Floats(mesh.uv, count * 2, "uv", true);
            if ((mesh.submeshes?.Length ?? 0) > 256) throw new ArgumentException("Trop de sous-maillages.");
            foreach (SubmeshRecord submesh in mesh.submeshes ?? Array.Empty<SubmeshRecord>())
                if (submesh?.triangles == null || submesh.triangles.Length % 3 != 0 || submesh.triangles.Any(index => index < 0 || index >= count))
                    throw new ArgumentException("Indices de triangles invalides.");
        }

        static void ValidateMaterials(MaterialRecord[] materials)
        {
            if ((materials?.Length ?? 0) > 256) throw new ArgumentException("Trop de matériaux.");
            foreach (MaterialRecord material in materials ?? Array.Empty<MaterialRecord>())
            {
                if (material == null) throw new ArgumentException("Matériau absent.");
                Floats(material.color, 4, "material.color");
                if (!Finite(material.metallic) || !Finite(material.roughness)) throw new ArgumentException("Matériau invalide.");
            }
        }
    }
}
