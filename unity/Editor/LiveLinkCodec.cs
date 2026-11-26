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
        public static bool AssetsDirty { get; private set; }

        public static Dictionary<string, LiveLinkObject> Discover(LiveLinkRoot root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (!Guid.TryParse(root.linkId, out _)) root.linkId = Guid.NewGuid().ToString("N");
            var result = new Dictionary<string, LiveLinkObject>();
            foreach (Transform child in root.transform) DiscoverRecursive(child, root, result);
            return result;
        }

        static void DiscoverRecursive(Transform transform, LiveLinkRoot root, Dictionary<string, LiveLinkObject> result)
        {
            if (transform.TryGetComponent<LiveLinkGenerated>(out _) || transform.TryGetComponent<LiveLinkRoot>(out _)) return;
            if (!transform.TryGetComponent<LiveLinkObject>(out var marker)) marker = transform.gameObject.AddComponent<LiveLinkObject>();
            if (!Guid.TryParse(marker.id, out _) || result.ContainsKey(marker.id))
            {
                marker.id = Guid.NewGuid().ToString("N");
                EditorUtility.SetDirty(marker);
                EditorSceneManager.MarkSceneDirty(root.gameObject.scene);
            }
            result.Add(marker.id, marker);
            CanonicalizeComponent(transform.gameObject);
            foreach (Transform child in transform) DiscoverRecursive(child, root, result);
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
            go.transform.localRotation *= Quaternion.Inverse(ComponentRotation);
            for (int i = 0; i < children.Count; i++) children[i].SetPositionAndRotation(matrices[i].position, matrices[i].rotation);
            GameObject generated = ComponentObject(go, true);
            if (camera != null)
            {
                Camera copy = generated.AddComponent<Camera>();
                EditorUtility.CopySerialized(camera, copy);
                Object.DestroyImmediate(camera);
            }
            if (light != null)
            {
                Light copy = generated.AddComponent<Light>();
                EditorUtility.CopySerialized(light, copy);
                Object.DestroyImmediate(light);
            }
        }

        static GameObject ComponentObject(GameObject parent, bool create)
        {
            foreach (Transform child in parent.transform)
                if (child.TryGetComponent<LiveLinkGenerated>(out _)) return child.gameObject;
            if (!create) return null;
            var childObject = new GameObject("__BUL_Component");
            childObject.AddComponent<LiveLinkGenerated>();
            childObject.transform.SetParent(parent.transform, false);
            childObject.transform.localRotation = ComponentRotation;
            return childObject;
        }

        public static Dictionary<string, RecordState> Capture(LiveLinkRoot root) => Capture(root, serializeSignatures: true);

        internal static Dictionary<string, RecordState> Capture(LiveLinkRoot root, bool serializeSignatures)
        {
            var markers = Discover(root);
            var result = new Dictionary<string, RecordState>(markers.Count);
            var materialCache = serializeSignatures ? null : new Dictionary<Material, MaterialRecord>();
            foreach (var pair in markers)
                result.Add(pair.Key, CaptureObject(root, pair.Value, serializeSignatures: serializeSignatures, materialCache: materialCache));
            return result;
        }

        /// <summary>Capture one already-discovered object after an incoming delta.</summary>
        internal static RecordState CaptureObject(LiveLinkRoot root, LiveLinkObject marker, bool includeGeometry = true,
            bool includeMaterials = true, bool serializeSignatures = false, Dictionary<Material, MaterialRecord> materialCache = null)
        {
            GameObject go = marker.gameObject;
            Transform t = marker.transform;
            go.TryGetComponent<MeshFilter>(out var filter);
            GameObject componentObject = ComponentObject(go, false);
            Camera camera = null;
            Light light = null;
            if (componentObject != null)
            {
                componentObject.TryGetComponent(out camera);
                componentObject.TryGetComponent(out light);
            }
            LiveLinkObject parent = null;
            if (t.parent != null && t.parent != root.transform) t.parent.TryGetComponent(out parent);
            var record = new ObjectRecord
            {
                id = marker.id, name = go.name,
                kind = filter != null ? "MESH" : camera != null ? "CAMERA" : light != null ? "LIGHT" : "EMPTY",
                parentId = parent != null ? parent.id : "",
                position = Vector(t.localPosition), rotation = QuaternionArray(t.localRotation), scale = Vector(t.localScale),
                visible = go.activeSelf
            };
            if (camera != null) record.camera = new CameraRecord
            {
                orthographic = camera.orthographic, fov = camera.fieldOfView,
                orthoSize = camera.orthographicSize, near = camera.nearClipPlane, far = camera.farClipPlane
            };
            if (light != null) record.light = new LightRecord
            {
                type = light.type == LightType.Directional ? "SUN" : light.type == LightType.Spot ? "SPOT" : "POINT",
                color = new[] { light.color.r, light.color.g, light.color.b }, energy = light.intensity * (light.type == LightType.Directional ? 1 : 100),
                range = light.range, spotAngle = light.spotAngle
            };
            string metadata = serializeSignatures ? LiveLinkJson.RecordJson(record) : null;
            string geometry = "";
            if (filter != null)
            {
                if (includeGeometry) record.mesh = LiveLinkMeshCache.Get(filter.sharedMesh, go.name, out geometry);
                if (includeMaterials)
                {
                    go.TryGetComponent<MeshRenderer>(out var renderer);
                    record.materials = ExportMaterials(renderer != null ? renderer.sharedMaterials : Array.Empty<Material>(), materialCache);
                }
            }
            return new RecordState
            {
                Record = record, Metadata = metadata, Geometry = geometry,
                Materials = serializeSignatures && record.materials != null ? LiveLinkJson.MaterialsJson(record.materials) : ""
            };
        }

        static float[] Vector(Vector3 v) => new[] { v.x, v.y, v.z };
        static float[] QuaternionArray(Quaternion q) => new[] { q.x, q.y, q.z, q.w };
        static float[] ColorArray(Color c) => new[] { c.r, c.g, c.b, c.a };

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
                    metallic = m != null && m.HasProperty("_Metallic") ? m.GetFloat("_Metallic") : 0,
                    roughness = m != null && m.HasProperty("_Smoothness") ? 1 - m.GetFloat("_Smoothness") : m != null && m.HasProperty("_Glossiness") ? 1 - m.GetFloat("_Glossiness") : .5f
                };
                if (m != null && cache != null) cache.Add(m, result[i]);
            }
            return result;
        }

        public static void Apply(LiveLinkRoot root, SyncMessage message)
        {
            using var work = new ApplyWork(root, message, null);
            while (!work.Step()) { }
        }

        internal sealed class ProgressiveState
        {
            internal readonly Dictionary<string, LiveLinkObject> Targets = new Dictionary<string, LiveLinkObject>();
            internal readonly Dictionary<string, Mesh> Meshes = new Dictionary<string, Mesh>();
            internal readonly Dictionary<string, Material[]> Palettes = new Dictionary<string, Material[]>();
            internal readonly HashSet<string> Applied = new HashSet<string>();
            internal int Total { get; }
            internal ProgressiveState(int total) => Total = total;
        }

        internal sealed class ApplyWork : IDisposable
        {
            const int OperationsPerTick = 96;
            const double BudgetMilliseconds = 10;
            readonly IEnumerator<int> operations;
            readonly string assetFolder;
            readonly LiveLinkRoot root;
            readonly Action<ObjectRecord, LiveLinkObject> applied;
            readonly Action beginAssetBatch;
            readonly Action markSceneChanged;
            AssetDatabase.AssetEditingScope assetBatch;
            bool sceneChanged;
            internal int Total { get; }
            internal int Applied { get; private set; }

            internal ApplyWork(LiveLinkRoot root, SyncMessage message, Action<ObjectRecord, LiveLinkObject> applied,
                ProgressiveState progressive = null)
            {
                this.root = root;
                this.applied = applied;
                beginAssetBatch = BeginAssetBatch;
                markSceneChanged = MarkSceneChanged;
                if (message.phase == "geometry")
                {
                    if (progressive == null) throw new ArgumentException("Hiérarchie progressive absente.");
                    var geometry = message.objects ?? Array.Empty<ObjectRecord>();
                    ValidateGeometryBatch(geometry, progressive);
                    assetFolder = EnsureFolder(root);
                    Total = geometry.Length;
                    operations = UpdateGeometry(geometry, progressive).GetEnumerator();
                    return;
                }
                var markers = Discover(root);
                Validate(message, markers);
                var incoming = message.objects ?? Array.Empty<ObjectRecord>();
                var removals = new HashSet<string>(message.deleted ?? Array.Empty<string>());
                if (message.full)
                {
                    var retained = new HashSet<string>(incoming.Select(x => x.id));
                    foreach (string id in markers.Keys)
                        if (!retained.Contains(id)) removals.Add(id);
                }
                if (incoming.Any(record => record.kind == "MESH" && (record.mesh != null || record.materials?.Length > 0)))
                    assetFolder = EnsureFolder(root);
                Total = incoming.Length + removals.Count;
                operations = UpdateScene(markers, incoming, removals).GetEnumerator();
            }

            IEnumerable<int> UpdateGeometry(ObjectRecord[] records, ProgressiveState state)
            {
                foreach (var record in records)
                {
                    if (!state.Meshes.TryGetValue(record.meshRef, out Mesh mesh))
                    {
                        mesh = ImportMesh(assetFolder, record.meshRef, record.mesh, beginAssetBatch, shared: true);
                        state.Meshes.Add(record.meshRef, mesh);
                    }
                    if (!state.Palettes.TryGetValue(record.materialRef, out var materials))
                    {
                        materials = ImportMaterials(assetFolder, record.materialRef, record.materials, beginAssetBatch, shared: true);
                        state.Palettes.Add(record.materialRef, materials);
                    }
                    LiveLinkObject marker = state.Targets[record.id];
                    if (marker != null && marker.transform.IsChildOf(root.transform))
                    {
                        var filter = marker.GetComponent<MeshFilter>();
                        var renderer = marker.GetComponent<MeshRenderer>();
                        if (filter != null && renderer != null)
                        {
                            ApplyMeshReferences(filter, renderer, mesh, materials, markSceneChanged);
                            record.kind = "MESH";
                            record.fields = new[] { "mesh", "materials" };
                            applied?.Invoke(record, marker);
                        }
                    }
                    state.Applied.Add(record.id);
                    Applied++;
                    yield return 0;
                }
            }

            static void ValidateGeometryBatch(ObjectRecord[] records, ProgressiveState state)
            {
                if (records.Length == 0 || records.Length > 384) throw new ArgumentException("Lot de géométrie invalide.");
                var definitions = new HashSet<string>();
                var palettes = new HashSet<string>();
                var unique = new HashSet<string>();
                foreach (var record in records)
                {
                    if (record == null || string.IsNullOrEmpty(record.id) || !state.Targets.ContainsKey(record.id) ||
                        !unique.Add(record.id) || !Guid.TryParseExact(record.meshRef, "N", out _) ||
                        !Guid.TryParseExact(record.materialRef, "N", out _))
                        throw new ArgumentException("Référence de géométrie invalide.");
                    if (record.mesh != null)
                    {
                        ValidateMesh(record.mesh);
                        definitions.Add(record.meshRef);
                    }
                    if (!definitions.Contains(record.meshRef) && !state.Meshes.ContainsKey(record.meshRef))
                        throw new ArgumentException("Maillage partagé introuvable.");
                    ValidateMaterials(record.materials);
                    if (record.materials != null) palettes.Add(record.materialRef);
                    if (!palettes.Contains(record.materialRef) && !state.Palettes.ContainsKey(record.materialRef))
                        throw new ArgumentException("Matériaux partagés introuvables.");
                }
            }

            internal bool Step()
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    for (int i = 0; i < OperationsPerTick; i++)
                    {
                        if (!operations.MoveNext()) return true;
                        if (elapsed.Elapsed.TotalMilliseconds >= BudgetMilliseconds) break;
                    }
                    return false;
                }
                finally
                {
                    var batch = assetBatch;
                    assetBatch = null;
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

            IEnumerable<int> UpdateScene(Dictionary<string, LiveLinkObject> markers, ObjectRecord[] incoming, HashSet<string> removals)
            {
                // Detach survivors so destruction of a parent cannot remove them.
                if (removals.Count != 0)
                    foreach (var pair in markers)
                    {
                        Transform child = pair.Value.transform;
                        if (!removals.Contains(pair.Key) && child.parent != root.transform)
                        {
                            var parent = child.parent.GetComponent<LiveLinkObject>();
                            if (parent != null && removals.Contains(parent.id))
                            {
                                MarkSceneChanged();
                                child.SetParent(root.transform, true);
                            }
                        }
                        yield return 0;
                    }
                var reparent = new HashSet<string>();
                foreach (ObjectRecord record in incoming)
                {
                    if (!markers.TryGetValue(record.id, out var marker))
                    {
                        MarkSceneChanged();
                        var go = new GameObject(record.name);
                        go.transform.SetParent(root.transform, false);
                        marker = go.AddComponent<LiveLinkObject>();
                        marker.id = record.id;
                        markers.Add(record.id, marker);
                    }
                    else if (ParentId(marker) != (record.parentId ?? ""))
                    {
                        MarkSceneChanged();
                        // Break old links before adding new links, including parent/child reversals.
                        marker.transform.SetParent(root.transform, false);
                    }
                    if (ParentId(marker) != (record.parentId ?? "")) reparent.Add(record.id);
                    yield return 0;
                }
                foreach (ObjectRecord record in incoming)
                {
                    var marker = markers[record.id];
                    Transform t = marker.transform;
                    if (reparent.Contains(record.id))
                    {
                        MarkSceneChanged();
                        t.SetParent(markers[record.parentId].transform, false);
                    }
                    var position = V3(record.position);
                    var rotation = new Quaternion(record.rotation[0], record.rotation[1], record.rotation[2], record.rotation[3]).normalized;
                    var scale = V3(record.scale);
                    if (!t.localPosition.Equals(position) || !t.localRotation.Equals(rotation) || !t.localScale.Equals(scale))
                    {
                        MarkSceneChanged();
                        t.SetLocalPositionAndRotation(position, rotation);
                        t.localScale = scale;
                        EditorUtility.SetDirty(t);
                    }
                    var go = marker.gameObject;
                    if (go.name != record.name)
                    {
                        MarkSceneChanged();
                        go.name = record.name;
                        EditorUtility.SetDirty(go);
                    }
                    ApplyComponents(marker, record, assetFolder, beginAssetBatch, markSceneChanged);
                    if (go.activeSelf != record.visible)
                    {
                        MarkSceneChanged();
                        go.SetActive(record.visible);
                        EditorUtility.SetDirty(go);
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
                        Object.DestroyImmediate(marker.gameObject);
                    }
                    Applied++;
                    yield return 0;
                }
            }

            string ParentId(LiveLinkObject marker)
            {
                Transform parent = marker.transform.parent;
                if (parent == root.transform) return "";
                return parent.GetComponent<LiveLinkObject>()?.id ?? "";
            }

            public void Dispose() => operations.Dispose();
        }

        static Vector3 V3(float[] a) => new Vector3(a[0], a[1], a[2]);
        static Color Col(float[] a) => new Color(a[0], a[1], a[2], a.Length > 3 ? a[3] : 1);

        static void ApplyComponents(LiveLinkObject marker, ObjectRecord record, string assetFolder, Action beginAssetBatch, Action markChanged)
        {
            GameObject go = marker.gameObject;
            if (record.kind != "MESH")
            {
                RemoveComponent<MeshFilter>(go, markChanged);
                RemoveComponent<MeshRenderer>(go, markChanged);
            }
            GameObject componentObject = ComponentObject(go, false);
            if (componentObject != null)
            {
                if (record.kind != "CAMERA") RemoveComponent<Camera>(componentObject, markChanged);
                if (record.kind != "LIGHT") RemoveComponent<Light>(componentObject, markChanged);
            }
            if (record.kind == "MESH")
            {
                MeshFilter filter = go.GetComponent<MeshFilter>();
                if (filter == null) { markChanged(); filter = go.AddComponent<MeshFilter>(); }
                MeshRenderer renderer = go.GetComponent<MeshRenderer>();
                if (renderer == null) { markChanged(); renderer = go.AddComponent<MeshRenderer>(); }
                Mesh mesh = record.mesh != null ? ImportMesh(assetFolder, record.id, record.mesh, beginAssetBatch) : null;
                var materials = record.materials != null ? ImportMaterials(assetFolder, record.id, record.materials, beginAssetBatch) : null;
                ApplyMeshReferences(filter, renderer, mesh, materials, markChanged);
            }
            else if (record.kind == "CAMERA")
            {
                GameObject target = ComponentObject(go, true);
                Camera camera = target.GetComponent<Camera>();
                if (camera == null) { markChanged(); camera = target.AddComponent<Camera>(); }
                if (record.camera != null && (camera.orthographic != record.camera.orthographic || camera.fieldOfView != record.camera.fov ||
                    camera.orthographicSize != record.camera.orthoSize || camera.nearClipPlane != record.camera.near || camera.farClipPlane != record.camera.far))
                {
                    markChanged();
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
                GameObject target = ComponentObject(go, true);
                Light light = target.GetComponent<Light>();
                if (light == null) { markChanged(); light = target.AddComponent<Light>(); }
                if (record.light == null) return;
                LightType type = record.light.type == "SUN" ? LightType.Directional : record.light.type == "SPOT" ? LightType.Spot : LightType.Point;
                Color color = Col(record.light.color);
                float intensity = record.light.energy / (type == LightType.Directional ? 1 : 100);
                if (light.type != type || !light.color.Equals(color) || light.intensity != intensity ||
                    light.range != record.light.range || light.spotAngle != record.light.spotAngle)
                {
                    markChanged();
                    light.type = type;
                    light.color = color;
                    light.intensity = intensity;
                    light.range = record.light.range;
                    light.spotAngle = record.light.spotAngle;
                    EditorUtility.SetDirty(light);
                }
            }
        }

        static void ApplyMeshReferences(MeshFilter filter, MeshRenderer renderer, Mesh mesh, Material[] materials, Action markChanged)
        {
            if (mesh != null && filter.sharedMesh != mesh)
            {
                markChanged();
                filter.sharedMesh = mesh;
                EditorUtility.SetDirty(filter);
            }
            if (materials == null) return;
            if (renderer.sharedMaterials.SequenceEqual(materials)) return;
            markChanged();
            renderer.sharedMaterials = materials;
            EditorUtility.SetDirty(renderer);
        }

        static void RemoveComponent<T>(GameObject go, Action markChanged) where T : Component
        {
            if (!go.TryGetComponent<T>(out var component)) return;
            markChanged();
            Object.DestroyImmediate(component);
        }

        static string EnsureFolder(LiveLinkRoot root)
        {
            if (!AssetDatabase.IsValidFolder(DataFolder)) AssetDatabase.CreateFolder("Assets", "BlenderUnityLiveData");
            string id = Guid.Parse(root.linkId).ToString("N");
            string folder = DataFolder + "/" + id;
            if (!AssetDatabase.IsValidFolder(folder)) AssetDatabase.CreateFolder(DataFolder, id);
            return folder;
        }

        static Mesh ImportMesh(string folder, string id, MeshRecord record, Action beginAssetBatch, bool shared = false)
        {
            string path = folder + "/" + Guid.Parse(id).ToString("N") + (shared ? "_shared_mesh.asset" : "_mesh.asset");
            Mesh mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            bool create = mesh == null;
            if (!create && LiveLinkMeshCache.ReuseIfUnchanged(mesh, record)) return mesh;
            if (create) mesh = new Mesh { name = System.IO.Path.GetFileNameWithoutExtension(path) };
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
                beginAssetBatch();
                AssetDatabase.CreateAsset(mesh, path);
            }
            else
            {
                EditorUtility.SetDirty(mesh);
                AssetsDirty = true;
            }
            LiveLinkMeshCache.PrimeFromImport(mesh, record);
            return mesh;
        }

        static Material[] ImportMaterials(string folder, string id, MaterialRecord[] records, Action beginAssetBatch, bool shared = false)
        {
            var result = new Material[records.Length];
            if (records.Length == 0) return result;
            Shader shader = null;
            string assetPrefix = folder + "/" + Guid.Parse(id).ToString("N") + (shared ? "_shared_material_" : "_material_");
            for (int i = 0; i < records.Length; i++)
            {
                string path = assetPrefix + i + ".mat";
                Material material = AssetDatabase.LoadAssetAtPath<Material>(path);
                string assetName = System.IO.Path.GetFileNameWithoutExtension(path);
                bool create = material == null;
                if (create)
                {
                    if (shader == null) shader = ImportShader();
                    material = new Material(shader) { name = assetName };
                }
                MaterialRecord record = records[i];
                bool changed = material.name != assetName;
                if (changed) material.name = assetName;
                string sourceName = record.name ?? "Material";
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
                    beginAssetBatch();
                    AssetDatabase.CreateAsset(material, path);
                }
                else if (changed)
                {
                    EditorUtility.SetDirty(material);
                    AssetsDirty = true;
                }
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
            return shader != null ? shader : Shader.Find("Hidden/InternalErrorShader");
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

        public static void SaveAssets()
        {
            if (!AssetsDirty) return;
            AssetDatabase.SaveAssets();
            AssetsDirty = false;
        }

        static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && Math.Abs(value) <= 1e12f;
        static void Floats(float[] array, int expected, string field, bool optional = false)
        {
            if (optional && (array == null || array.Length == 0)) return;
            if (array == null || (expected >= 0 && array.Length != expected) || array.Any(v => !Finite(v)))
                throw new ArgumentException("Données invalides : " + field);
        }

        public static void Validate(SyncMessage message, Dictionary<string, LiveLinkObject> existing)
        {
            if (message == null || message.protocol != 1 || message.type != "sync") throw new ArgumentException("Protocole incompatible.");
            ObjectRecord[] records = message.objects ?? Array.Empty<ObjectRecord>();
            if (records.Length > 100000) throw new ArgumentException("Trop d'objets.");
            var parents = new Dictionary<string, string>();
            if (!message.full)
                foreach (var pair in existing)
                {
                    var parent = pair.Value.transform.parent.GetComponent<LiveLinkObject>();
                    parents[pair.Key] = parent != null ? parent.id : "";
                }
            var received = new HashSet<string>();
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
                parents[record.id] = record.parentId ?? "";
                if (record.kind == "MESH" && record.mesh != null) ValidateMesh(record.mesh);
                if (record.kind == "MESH") ValidateMaterials(record.materials);
                if (record.kind == "LIGHT" && record.light != null)
                {
                    Floats(record.light.color, -1, "light.color");
                    if (record.light.color.Length < 3 || record.light.color.Length > 4 || !Finite(record.light.energy) || record.light.energy < 0 || !Finite(record.light.range) || record.light.range <= 0 || !Finite(record.light.spotAngle)) throw new ArgumentException("Lumière invalide.");
                }
                if (record.kind == "CAMERA" && record.camera != null && (!Finite(record.camera.fov) || record.camera.fov <= 0 || record.camera.fov >= 180 || !Finite(record.camera.orthoSize) || record.camera.orthoSize <= 0 || !Finite(record.camera.near) || record.camera.near <= 0 || !Finite(record.camera.far) || record.camera.far <= record.camera.near)) throw new ArgumentException("Caméra invalide.");
            }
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
