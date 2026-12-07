using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;

namespace BlenderUnityLive.Editor
{
    /// <summary>
    /// Main-thread cache shared by all objects using the same Mesh. Wire records
    /// are immutable after publication: a changed mesh receives a new record and
    /// revision, so existing outgoing baselines keep their original payload.
    /// </summary>
    [InitializeOnLoad]
    public static class LiveLinkMeshCache
    {
        const double VerifyInterval = 2.0;
        const double UnusedLifetime = 10.0;
        const double SuppressImportTimeout = 5.0;
        const int MaxMeshesPerUpdate = 8;
        const int VertexBudgetPerUpdate = 250000;
        const int MaxScratchCapacity = 65536;
        const double MillisecondBudget = 2.0;

        sealed class Entry
        {
#if UNITY_6000_2_OR_NEWER
            internal EntityId Id;
#else
            internal int Id;
#endif
            internal Mesh Mesh;
            internal MeshRecord Record;
            internal string Signature;
            internal int DirtyCount;
            internal int VertexCount;
            internal int SubmeshCount;
            internal Bounds Bounds;
            internal double LastUse;
            internal double NextVerify;
            internal bool Immediate;
            internal bool Scheduled;
            internal bool ImportPrimed;
            internal bool Warned;
            internal string AssetPath;
            internal string Error;
        }

#if UNITY_6000_2_OR_NEWER
        static readonly Dictionary<EntityId, Entry> Entries = new Dictionary<EntityId, Entry>();
        static EntityId GetMeshId(Mesh mesh) => mesh.GetEntityId();
#else
        static readonly Dictionary<int, Entry> Entries = new Dictionary<int, Entry>();
        static int GetMeshId(Mesh mesh) => mesh.GetInstanceID();
#endif
        static readonly List<Entry> Ring = new List<Entry>();
        static List<Vector3> vertices = new List<Vector3>();
        static List<Vector3> normals = new List<Vector3>();
        static List<Vector2> uv = new List<Vector2>();
        static List<int> triangles = new List<int>();
        static int cursor;
        static double nextPrune;
        static bool pausedForImport;
        static readonly Dictionary<string, double> SuppressedImportPaths = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        static readonly MeshRecord Empty = new MeshRecord
        {
            vertices = Array.Empty<float>(), normals = Array.Empty<float>(), uv = Array.Empty<float>(), submeshes = Array.Empty<SubmeshRecord>()
        };

        static LiveLinkMeshCache()
        {
            EditorApplication.update += Update;
            AssemblyReloadEvents.beforeAssemblyReload += Clear;
            Undo.undoRedoPerformed += ScheduleAll;
            Undo.postprocessModifications += Modified;
        }

        /// <summary>Force refresh on the next capture after a known in-place edit.</summary>
        public static void Invalidate(Mesh mesh)
        {
            if (mesh != null && Entries.TryGetValue(GetMeshId(mesh), out Entry entry))
            {
                entry.Immediate = true;
                entry.Scheduled = false;
                entry.Error = null;
                entry.NextVerify = 0;
            }
        }

        internal static void SuppressContainerImport(string assetPath)
        {
            if (!string.IsNullOrEmpty(assetPath)) SuppressedImportPaths[assetPath] = EditorApplication.timeSinceStartup + SuppressImportTimeout;
        }

        static void TrimScratch()
        {
            if (vertices.Capacity > MaxScratchCapacity) vertices = new List<Vector3>();
            if (normals.Capacity > MaxScratchCapacity) normals = new List<Vector3>();
            if (uv.Capacity > MaxScratchCapacity) uv = new List<Vector2>();
            if (triangles.Capacity > MaxScratchCapacity) triangles = new List<int>();
        }

        public static void Clear()
        {
            Entries.Clear(); Ring.Clear(); cursor = 0;
            pausedForImport = false;
            SuppressedImportPaths.Clear();
            // Release scratch buffers belonging to deleted or previously huge meshes.
            vertices = new List<Vector3>(); normals = new List<Vector3>(); uv = new List<Vector2>(); triangles = new List<int>();
        }

        static void ScheduleAll()
        {
            foreach (Entry entry in Ring) Schedule(entry);
        }

        static void Schedule(Entry entry)
        {
            entry.NextVerify = 0; entry.Scheduled = true; entry.Error = null;
        }

        static UndoPropertyModification[] Modified(UndoPropertyModification[] modifications)
        {
            foreach (UndoPropertyModification modification in modifications)
            {
                Mesh mesh = modification.currentValue?.target as Mesh;
                if (mesh != null && Entries.TryGetValue(GetMeshId(mesh), out Entry entry)) Schedule(entry);
            }
            return modifications;
        }

        internal static void AssetsChanged(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            if (Entries.Count == 0)
            {
                SuppressedImportPaths.Clear();
                return;
            }
            var paths = new HashSet<string>(imported, StringComparer.OrdinalIgnoreCase);
            paths.UnionWith(deleted); paths.UnionWith(moved); paths.UnionWith(movedFrom);
            HashSet<string> consumed = null;
            foreach (Entry entry in Ring)
            {
                string entryPath = entry.AssetPath ?? "";
                if (entry.Mesh != null && paths.Contains(entryPath))
                {
                    entry.AssetPath = AssetDatabase.GetAssetPath(entry.Mesh);
                    if (entry.ImportPrimed)
                    {
                        // Saving our freshly seeded .asset is not a new mesh
                        // mutation. Do not reread an entire initial import.
                        entry.ImportPrimed = false;
                        Stamp(entry);
                    }
                    else if (SuppressedImportPaths.TryGetValue(entryPath, out double expiresAt) && EditorApplication.timeSinceStartup <= expiresAt)
                    {
                        consumed ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        consumed.Add(entryPath);
                    }
                    else Schedule(entry);
                }
            }
            if (consumed != null)
                foreach (string path in consumed)
                    SuppressedImportPaths.Remove(path);
        }

        internal static MeshRecord Get(Mesh mesh, string objectName, out string signature)
        {
            if (mesh == null) { signature = "empty-mesh"; return Empty; }
            var id = GetMeshId(mesh);
            if (!Entries.TryGetValue(id, out Entry entry) || entry.Mesh != mesh)
            {
                entry = new Entry { Id = id, Mesh = mesh, Immediate = true, AssetPath = AssetDatabase.GetAssetPath(mesh) };
                Entries[id] = entry;
                Ring.Add(entry);
            }
            entry.LastUse = EditorApplication.timeSinceStartup;
            // These are O(1) properties. Normal/UV/index-only edits without a
            // dirty notification are covered by the independent periodic sweep.
            if (entry.Immediate || entry.Scheduled || entry.Record == null || entry.VertexCount != mesh.vertexCount || entry.SubmeshCount != mesh.subMeshCount ||
                entry.DirtyCount != EditorUtility.GetDirtyCount(mesh) || !entry.Bounds.Equals(mesh.bounds))
                Verify(entry, objectName);
            if (entry.Error != null) throw new InvalidOperationException(entry.Error);
            signature = entry.Signature;
            return entry.Record;
        }

        /// <summary>Reads a temporary baked mesh without retaining it in the cache.</summary>
        internal static MeshRecord ReadTransient(Mesh mesh, string objectName, out string signature)
        {
            if (mesh == null) { signature = "empty-mesh"; return Empty; }
            try
            {
                vertices.Clear(); normals.Clear(); uv.Clear();
                mesh.GetVertices(vertices); mesh.GetNormals(normals); mesh.GetUVs(0, uv);
                int count = mesh.subMeshCount;
                var subs = new SubmeshRecord[count];
                for (int i = 0; i < count; i++)
                {
                    if (mesh.GetTopology(i) != MeshTopology.Triangles)
                    {
                        string label = string.IsNullOrEmpty(objectName) ? mesh.name : objectName;
                        UnityEngine.Debug.LogWarning("Blender Unity Live : seuls les sous-maillages triangulés sont liés (« " + label + " »). Exporté comme maillage vide.");
                        signature = "empty-mesh";
                        return Empty;
                    }
                    triangles.Clear(); mesh.GetTriangles(triangles, i);
                    subs[i] = new SubmeshRecord { triangles = triangles.ToArray() };
                }
                var record = new MeshRecord
                {
                    vertices = Flatten(vertices),
                    normals = Flatten(normals),
                    uv = Flatten(uv),
                    submeshes = subs
                };
                signature = Fingerprint(record);
                return record;
            }
            finally { TrimScratch(); }
        }

        /// <summary>
        /// Seed a mesh just applied by the importer without reading its vertices
        /// back from Unity. Arrays must not be mutated after this call.
        /// </summary>
        public static void PrimeFromImport(Mesh mesh, MeshRecord record) => Prime(mesh, record, true);

        static void Prime(Mesh mesh, MeshRecord record, bool written)
        {
            if (mesh == null || record == null) return;
            var id = GetMeshId(mesh);
            if (!Entries.TryGetValue(id, out Entry entry) || entry.Mesh != mesh)
            {
                entry = new Entry { Id = id, Mesh = mesh, AssetPath = AssetDatabase.GetAssetPath(mesh) };
                Entries[id] = entry;
                Ring.Add(entry);
            }
            float[] receivedNormals = record.normals;
            if ((receivedNormals == null || receivedNormals.Length == 0) && mesh.vertexCount > 0)
            {
                normals.Clear(); mesh.GetNormals(normals); receivedNormals = Flatten(normals);
            }
            entry.Record = new MeshRecord
            {
                vertices = record.vertices, normals = receivedNormals ?? Array.Empty<float>(),
                uv = record.uv ?? Array.Empty<float>(), submeshes = record.submeshes ?? Array.Empty<SubmeshRecord>()
            };
            entry.Signature = Fingerprint(entry.Record);
            entry.ImportPrimed = written;
            entry.LastUse = EditorApplication.timeSinceStartup;
            entry.Error = null;
            Stamp(entry);
        }

        // Compare the live mesh, not a previous message. Unity scripts can edit
        // the same asset in place without delivering a dirty notification.
        internal static bool ReuseIfUnchanged(Mesh mesh, MeshRecord record)
        {
            if (!mesh.isReadable || mesh.vertexCount != record.vertices.Length / 3 ||
                mesh.subMeshCount != (record.submeshes?.Length ?? 0) ||
                mesh.indexFormat != (mesh.vertexCount > 65535 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16))
                return false;
            // Missing normals request a recalculation. Without source normals we
            // cannot prove that the current normals are what the importer would generate.
            if (mesh.vertexCount != 0 && (record.normals == null || record.normals.Length == 0)) return false;

            try
            {
                vertices.Clear();
                mesh.GetVertices(vertices);
                if (!Equal(record.vertices, vertices)) return false;
                normals.Clear();
                mesh.GetNormals(normals);
                if (!Equal(record.normals ?? Array.Empty<float>(), normals)) return false;
                uv.Clear();
                mesh.GetUVs(0, uv);
                if (!Equal(record.uv ?? Array.Empty<float>(), uv)) return false;
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    if (mesh.GetTopology(i) != MeshTopology.Triangles) return false;
                    triangles.Clear();
                    mesh.GetTriangles(triangles, i);
                    if (!Equal(record.submeshes[i].triangles, triangles)) return false;
                }

                // Refresh the export baseline immediately, including after an opaque
                // scripted edit restored the source data before this comparison.
                Prime(mesh, record, false);
                return true;
            }
            finally { TrimScratch(); }
        }

        // Stable across cache eviction/rebuild. This only runs when publishing a
        // changed/received payload, never for an unchanged capture or fallback.
        internal static string Fingerprint(MeshRecord record)
        {
            ulong a = 14695981039346656037UL, b = 7809847782465536322UL;
            Hash(ref a, ref b, record.vertices);
            Hash(ref a, ref b, record.normals);
            Hash(ref a, ref b, record.uv);
            Mix(ref a, ref b, (uint)record.submeshes.Length);
            foreach (SubmeshRecord submesh in record.submeshes)
            {
                Mix(ref a, ref b, (uint)submesh.triangles.Length);
                foreach (int index in submesh.triangles) Mix(ref a, ref b, (uint)index);
            }
            return a.ToString("x16") + b.ToString("x16");
        }
        static void Hash(ref ulong a, ref ulong b, float[] values)
        {
            Mix(ref a, ref b, (uint)values.Length);
            foreach (float value in values) Mix(ref a, ref b, value == 0 ? 0U : unchecked((uint)BitConverter.SingleToInt32Bits(value)));
        }
        static void Mix(ref ulong a, ref ulong b, uint value)
        {
            unchecked
            {
                a = (a ^ value) * 1099511628211UL;
                b ^= value + 0x9e3779b9UL + (b << 6) + (b >> 2);
                b *= 14029467366897019727UL;
            }
        }

        static void Stamp(Entry entry)
        {
            entry.Immediate = false;
            entry.Scheduled = false;
            entry.DirtyCount = EditorUtility.GetDirtyCount(entry.Mesh);
            entry.VertexCount = entry.Mesh.vertexCount;
            entry.SubmeshCount = entry.Mesh.subMeshCount;
            entry.Bounds = entry.Mesh.bounds;
            entry.NextVerify = EditorApplication.timeSinceStartup + VerifyInterval;
            if (entry.LastUse == 0) entry.LastUse = EditorApplication.timeSinceStartup;
        }

        static void WarnOnce(Entry entry, string message)
        {
            if (entry.Warned) return;
            entry.Warned = true;
            UnityEngine.Debug.LogWarning(message, entry.Mesh);
        }

        static void Verify(Entry entry, string objectName = null)
        {
            Mesh mesh = entry.Mesh;
            if (mesh == null) return;
            if (!mesh.isReadable)
            {
                string label = string.IsNullOrEmpty(objectName) ? mesh.name : objectName;
                WarnOnce(entry, "Blender Unity Live : maillage « " + label + " » illisible (Read/Write désactivé). Exporté comme maillage vide.");
                entry.Record = Empty;
                entry.Signature = "empty-mesh";
                entry.Error = null;
                Stamp(entry);
                return;
            }
            try
            {
                vertices.Clear(); normals.Clear(); uv.Clear();
                mesh.GetVertices(vertices); mesh.GetNormals(normals); mesh.GetUVs(0, uv);
                MeshRecord previous = entry.Record;
                bool verticesChanged = previous == null || !Equal(previous.vertices, vertices);
                bool normalsChanged = previous == null || !Equal(previous.normals, normals);
                bool uvChanged = previous == null || !Equal(previous.uv, uv);
                SubmeshRecord[] subs = null;
                int count = mesh.subMeshCount;
                if (previous == null || previous.submeshes.Length != count) subs = new SubmeshRecord[count];
                for (int i = 0; i < count; i++)
                {
                    if (mesh.GetTopology(i) != MeshTopology.Triangles)
                    {
                        WarnOnce(entry, "Blender Unity Live : seuls les sous-maillages triangulés sont liés (« " + mesh.name + " »). Exporté comme maillage vide.");
                        entry.Record = Empty;
                        entry.Signature = "empty-mesh";
                        entry.Error = null;
                        Stamp(entry);
                        return;
                    }
                    triangles.Clear(); mesh.GetTriangles(triangles, i);
                    bool changed = previous == null || i >= previous.submeshes.Length || !Equal(previous.submeshes[i].triangles, triangles);
                    if (changed)
                    {
                        if (subs == null) { subs = new SubmeshRecord[count]; Array.Copy(previous.submeshes, subs, count); }
                        subs[i] = new SubmeshRecord { triangles = triangles.ToArray() };
                    }
                    else if (subs != null) subs[i] = previous.submeshes[i];
                }
                if (verticesChanged || normalsChanged || uvChanged || subs != null)
                {
                    entry.Record = new MeshRecord
                    {
                        vertices = verticesChanged ? Flatten(vertices) : previous.vertices,
                        normals = normalsChanged ? Flatten(normals) : previous.normals,
                        uv = uvChanged ? Flatten(uv) : previous.uv,
                        submeshes = subs ?? previous.submeshes
                    };
                    entry.Signature = Fingerprint(entry.Record);
                }
                entry.Error = null;
                Stamp(entry);
            }
            finally { TrimScratch(); }
        }

        static bool Equal(float[] values, List<Vector3> vectors)
        {
            if (values == null || values.Length != vectors.Count * 3) return false;
            for (int i = 0; i < vectors.Count; i++)
            {
                Vector3 v = vectors[i]; int j = i * 3;
                if (values[j] != v.x || values[j + 1] != v.y || values[j + 2] != v.z) return false;
            }
            return true;
        }
        static bool Equal(float[] values, List<Vector2> vectors)
        {
            if (values == null || values.Length != vectors.Count * 2) return false;
            for (int i = 0; i < vectors.Count; i++) { Vector2 v = vectors[i]; if (values[i * 2] != v.x || values[i * 2 + 1] != v.y) return false; }
            return true;
        }
        static bool Equal(int[] values, List<int> indices)
        {
            if (values == null || values.Length != indices.Count) return false;
            for (int i = 0; i < indices.Count; i++) if (values[i] != indices[i]) return false;
            return true;
        }
        static float SanitizeFloat(float value) => float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;
        static float[] Flatten(List<Vector3> vectors)
        {
            var result = new float[vectors.Count * 3];
            for (int i = 0; i < vectors.Count; i++) { Vector3 v = vectors[i]; result[i * 3] = SanitizeFloat(v.x); result[i * 3 + 1] = SanitizeFloat(v.y); result[i * 3 + 2] = SanitizeFloat(v.z); }
            return result;
        }
        static float[] Flatten(List<Vector2> vectors)
        {
            var result = new float[vectors.Count * 2];
            for (int i = 0; i < vectors.Count; i++) { Vector2 v = vectors[i]; result[i * 2] = SanitizeFloat(v.x); result[i * 2 + 1] = SanitizeFloat(v.y); }
            return result;
        }

        static void Update()
        {
            if (Ring.Count == 0 || EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode) return;
            double now = EditorApplication.timeSinceStartup;
            if (LiveLinkService.IsImporting || LiveLinkService.IsStreaming) { pausedForImport = true; return; }
            if (pausedForImport)
            {
                // A long staged import is active use, even though outgoing
                // capture is paused until the scene is complete.
                foreach (Entry entry in Ring) entry.LastUse = now;
                nextPrune = now + 2;
                pausedForImport = false;
            }
            if (now >= nextPrune)
            {
                nextPrune = now + 2;
                if (SuppressedImportPaths.Count > 0)
                {
                    List<string> expired = null;
                    foreach (var pair in SuppressedImportPaths)
                        if (now > pair.Value) (expired ??= new List<string>()).Add(pair.Key);
                    if (expired != null)
                        foreach (string path in expired)
                            SuppressedImportPaths.Remove(path);
                }
                for (int i = Ring.Count - 1; i >= 0; i--)
                {
                    Entry entry = Ring[i];
                    if (entry.Mesh == null || now - entry.LastUse > UnusedLifetime)
                    {
                        if (Entries.TryGetValue(entry.Id, out Entry current) && ReferenceEquals(current, entry)) Entries.Remove(entry.Id);
                        Ring.RemoveAt(i);
                    }
                }
                if (Ring.Count == 0) { Clear(); return; }
            }
            var watch = Stopwatch.StartNew();
            int verified = 0, visited = 0, workVertices = 0;
            // A single Mesh API read cannot be interrupted. The time/vertex
            // budgets are therefore soft limits around whole distinct meshes.
            while (visited < Math.Min(Ring.Count, 128) && verified < MaxMeshesPerUpdate && workVertices < VertexBudgetPerUpdate && watch.Elapsed.TotalMilliseconds < MillisecondBudget)
            {
                if (cursor >= Ring.Count) cursor = 0;
                Entry entry = Ring[cursor++]; visited++;
                if (entry.Mesh == null || entry.Error != null || entry.NextVerify > now) continue;
                try { Verify(entry); }
                catch (Exception ex) { entry.Error = ex.Message; entry.NextVerify = now + VerifyInterval; }
                workVertices += entry.VertexCount;
                verified++;
            }
        }
    }

    sealed class LiveLinkMeshAssetPostprocessor : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            => LiveLinkMeshCache.AssetsChanged(imported, deleted, moved, movedFrom);
    }
}
