using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace BlenderUnityLive.Editor
{
    /// <summary>
    /// JsonUtility creates inline class instances for missing JSON members. The
    /// wire protocol needs a real distinction between an omitted mesh and an
    /// empty mesh, so presence is read explicitly and null fields are omitted.
    /// </summary>
    public static class LiveLinkJson
    {
        public static SyncMessage Parse(string json)
        {
            var scanner = new Scanner(json);
            var root = scanner.Properties(0, out int end);
            scanner.RequireEnd(end);
            if (!root.ContainsKey("protocol") || !root.ContainsKey("type") || !root.ContainsKey("source") || !root.ContainsKey("session")) throw new ArgumentException("En-tête de protocole incomplet.");
            SyncMessage message = JsonUtility.FromJson<SyncMessage>(json);
            bool geometry = message.phase == "geometry";
            int geometryBudget = 128 * 1024 * 1024;
            if (root.TryGetValue("objects", out Slice objects) && !scanner.IsNull(objects))
            {
                var entries = scanner.Elements(objects.Start);
                if (message.objects == null || message.objects.Length != entries.Count) throw new ArgumentException("Tableau objets invalide.");
                for (int i = 0; i < entries.Count; i++)
                {
                    var properties = scanner.Properties(entries[i].Start, out _);
                    if (!properties.ContainsKey("id")) throw new ArgumentException("Identité objet absente.");
                    if (!geometry && message.type != "live_transform")
                        foreach (string field in new[] { "name", "kind", "parentId", "position", "rotation", "scale", "visible" })
                            if (!properties.ContainsKey(field)) throw new ArgumentException("Champ objet absent : " + field);
                    ObjectRecord record = message.objects[i];
                    if (record == null) throw new ArgumentException("Objet nul.");
                    if (!Present(properties, scanner, "mesh")) record.mesh = null;
                    if (!Present(properties, scanner, "fields")) record.fields = null;
                    if (!Present(properties, scanner, "materials")) record.materials = null;
                    if (!Present(properties, scanner, "light")) record.light = null;
                    if (!Present(properties, scanner, "camera")) record.camera = null;
                    if (Present(properties, scanner, "meshData"))
                    {
                        if (record.mesh != null) throw new ArgumentException("Deux charges de maillage présentes.");
                        record.mesh = ProgressiveMesh.Decode(record.meshData, ref geometryBudget);
                        record.meshData = null;
                    }
                }
            }
            else message.objects = null;
            if (!root.ContainsKey("deleted")) message.deleted = null;
            return message;
        }

        static bool Present(Dictionary<string, Slice> fields, Scanner scanner, string field) => fields.TryGetValue(field, out Slice value) && !scanner.IsNull(value);

        public static string Serialize(SyncMessage message)
        {
            var b = new StringBuilder(1024);
            b.Append("{\"protocol\":").Append(message.protocol).Append(",\"type\":"); String(b, message.type);
            b.Append(",\"source\":"); String(b, message.source);
            b.Append(",\"session\":"); String(b, message.session);
            if (message.live != 0) b.Append(",\"live\":").Append(message.live);
            if (message.progressive != 0) b.Append(",\"progressive\":").Append(message.progressive);
            if (message.unityInit != 0) b.Append(",\"unityInit\":").Append(message.unityInit);
            if (message.previewCamera != 0) b.Append(",\"previewCamera\":").Append(message.previewCamera);
            if (message.binaryMesh != 0) b.Append(",\"binaryMesh\":").Append(message.binaryMesh);
            if (message.initialSource != null) { b.Append(",\"initialSource\":"); String(b, message.initialSource); }
            if (message.phase != null) { b.Append(",\"phase\":"); String(b, message.phase); }
            if (message.meshTotal != 0) b.Append(",\"meshTotal\":").Append(message.meshTotal);
            if (message.type == "preview_request")
            {
                b.Append(",\"previewEnabled\":").Append(message.previewEnabled ? "true" : "false");
                if (message.previewShm) b.Append(",\"previewShm\":true");
            }
            if (message.previewFormat != null) { b.Append(",\"previewFormat\":"); String(b, message.previewFormat); }
            if (message.previewShmName != null) { b.Append(",\"previewShmName\":"); String(b, message.previewShmName); }
            if (message.previewShmOffset != 0) b.Append(",\"previewShmOffset\":").Append(message.previewShmOffset);
            if (message.previewWidth != 0) b.Append(",\"previewWidth\":").Append(message.previewWidth);
            if (message.previewHeight != 0) b.Append(",\"previewHeight\":").Append(message.previewHeight);
            if (message.previewFps != 0) b.Append(",\"previewFps\":").Append(message.previewFps);
            if (message.previewQuality != 0) b.Append(",\"previewQuality\":").Append(message.previewQuality);
            if (message.frame != null) { b.Append(",\"frame\":"); String(b, message.frame); }
            if (message.sceneId != null) { b.Append(",\"sceneId\":"); String(b, message.sceneId); }
            if (message.sceneName != null) { b.Append(",\"sceneName\":"); String(b, message.sceneName); }
            if (message.status != null) { b.Append(",\"status\":"); String(b, message.status); }
            if (message.resume) b.Append(",\"resume\":true");
            if (message.modal) b.Append(",\"modal\":true");
            if (message.sequence != 0) b.Append(",\"sequence\":").Append(message.sequence);
            if (message.received != 0) b.Append(",\"received\":").Append(message.received);
            if (message.stamp > 0 && !double.IsInfinity(message.stamp))
            {
                b.Append(",\"stamp\":").Append(message.stamp.ToString("R", CultureInfo.InvariantCulture));
                b.Append(",\"unityWait\":"); Number(b, message.unityWait);
                b.Append(",\"unityRender\":"); Number(b, message.unityRender);
                b.Append(",\"unityReadback\":"); Number(b, message.unityReadback);
            }
            if (message.type == "sync")
            {
                b.Append(",\"full\":").Append(message.full ? "true" : "false");
                b.Append(",\"objects\":[");
                ObjectRecord[] objects = message.objects ?? Array.Empty<ObjectRecord>();
                for (int i = 0; i < objects.Length; i++) { if (i > 0) b.Append(','); Record(b, objects[i]); }
                b.Append("],\"deleted\":[");
                string[] deleted = message.deleted ?? Array.Empty<string>();
                for (int i = 0; i < deleted.Length; i++) { if (i > 0) b.Append(','); String(b, deleted[i]); }
                b.Append(']');
            }
            return b.Append('}').ToString();
        }

        static void Record(StringBuilder b, ObjectRecord r)
        {
            b.Append("{\"id\":"); String(b, r.id); b.Append(",\"name\":"); String(b, r.name);
            b.Append(",\"kind\":"); String(b, r.kind); b.Append(",\"parentId\":"); String(b, r.parentId ?? "");
            b.Append(",\"position\":"); Floats(b, r.position); b.Append(",\"rotation\":"); Floats(b, r.rotation);
            b.Append(",\"scale\":"); Floats(b, r.scale); b.Append(",\"visible\":").Append(r.visible ? "true" : "false");
            if (r.fields != null)
            {
                b.Append(",\"fields\":[");
                for (int i = 0; i < r.fields.Length; i++) { if (i > 0) b.Append(','); String(b, r.fields[i]); }
                b.Append(']');
            }
            if (r.mesh != null) { b.Append(",\"mesh\":"); Mesh(b, r.mesh); }
            if (r.meshRef != null) { b.Append(",\"meshRef\":"); String(b, r.meshRef); }
            if (r.meshData != null) { b.Append(",\"meshData\":"); String(b, r.meshData); }
            if (r.materialRef != null) { b.Append(",\"materialRef\":"); String(b, r.materialRef); }
            if (r.materials != null) { b.Append(",\"materials\":"); Materials(b, r.materials); }
            if (r.light != null)
            {
                b.Append(",\"light\":{\"type\":"); String(b, r.light.type); b.Append(",\"color\":"); Floats(b, r.light.color);
                b.Append(",\"energy\":"); Number(b, r.light.energy); b.Append(",\"range\":"); Number(b, r.light.range);
                b.Append(",\"spotAngle\":"); Number(b, r.light.spotAngle); b.Append('}');
            }
            if (r.camera != null)
            {
                b.Append(",\"camera\":{\"orthographic\":").Append(r.camera.orthographic ? "true" : "false");
                b.Append(",\"fov\":"); Number(b, r.camera.fov); b.Append(",\"orthoSize\":"); Number(b, r.camera.orthoSize);
                b.Append(",\"near\":"); Number(b, r.camera.near); b.Append(",\"far\":"); Number(b, r.camera.far); b.Append('}');
            }
            b.Append('}');
        }

        static void Mesh(StringBuilder b, MeshRecord m)
        {
            b.Append("{\"vertices\":"); Floats(b, m.vertices); b.Append(",\"normals\":"); Floats(b, m.normals);
            b.Append(",\"uv\":"); Floats(b, m.uv); b.Append(",\"submeshes\":[");
            SubmeshRecord[] subs = m.submeshes ?? Array.Empty<SubmeshRecord>();
            for (int i = 0; i < subs.Length; i++)
            {
                if (i > 0) b.Append(','); b.Append("{\"triangles\":[");
                int[] triangles = subs[i]?.triangles ?? Array.Empty<int>();
                for (int j = 0; j < triangles.Length; j++) { if (j > 0) b.Append(','); b.Append(triangles[j]); }
                b.Append("]}");
            }
            b.Append("]}");
        }

        static void Materials(StringBuilder b, MaterialRecord[] materials)
        {
            b.Append('[');
            for (int i = 0; i < materials.Length; i++)
            {
                if (i > 0) b.Append(','); MaterialRecord m = materials[i];
                if (m == null)
                {
                    b.Append("{\"name\":\"Material\",\"color\":[0.5,0.5,0.5,1],\"metallic\":0,\"roughness\":0.5}");
                    continue;
                }
                b.Append("{\"name\":"); String(b, m.name); b.Append(",\"color\":"); Floats(b, m.color);
                b.Append(",\"metallic\":"); Number(b, m.metallic); b.Append(",\"roughness\":"); Number(b, m.roughness); b.Append('}');
            }
            b.Append(']');
        }

        static void Number(StringBuilder b, float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) value = 0f;
            b.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }
        static void Floats(StringBuilder b, float[] values)
        {
            b.Append('[');
            if (values != null) for (int i = 0; i < values.Length; i++) { if (i > 0) b.Append(','); Number(b, values[i]); }
            b.Append(']');
        }
        static void String(StringBuilder b, string value)
        {
            b.Append('"');
            foreach (char c in value ?? "")
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    default: if (c < 32) b.Append("\\u").Append(((int)c).ToString("x4")); else b.Append(c); break;
                }
            }
            b.Append('"');
        }

        readonly struct Slice
        {
            internal readonly int Start;
            internal readonly int End;
            internal Slice(int start, int end) { Start = start; End = end; }
        }

        sealed class Scanner
        {
            readonly string text;
            internal Scanner(string text) { this.text = text ?? throw new ArgumentNullException(nameof(text)); }
            void Space(ref int p) { while (p < text.Length && char.IsWhiteSpace(text[p])) p++; }
            void Need(ref int p, char c) { Space(ref p); if (p >= text.Length || text[p++] != c) throw new ArgumentException("JSON invalide."); }
            internal void RequireEnd(int p) { Space(ref p); if (p != text.Length) throw new ArgumentException("Texte après le message JSON."); }
            internal bool IsNull(Slice s) => s.End - s.Start == 4 && string.CompareOrdinal(text, s.Start, "null", 0, 4) == 0;

            internal Dictionary<string, Slice> Properties(int start, out int end)
            {
                int p = start; Need(ref p, '{'); Space(ref p);
                var fields = new Dictionary<string, Slice>();
                if (p < text.Length && text[p] == '}') { end = p + 1; return fields; }
                while (true)
                {
                    string name = ReadString(ref p); Need(ref p, ':'); Space(ref p);
                    int valueStart = p; Skip(ref p, 0);
                    if (fields.ContainsKey(name)) throw new ArgumentException("Champ JSON dupliqué : " + name);
                    fields.Add(name, new Slice(valueStart, p));
                    Space(ref p);
                    if (p < text.Length && text[p] == '}') { end = p + 1; return fields; }
                    Need(ref p, ',');
                }
            }

            internal List<Slice> Elements(int start)
            {
                int p = start; Need(ref p, '['); Space(ref p);
                var result = new List<Slice>();
                if (p < text.Length && text[p] == ']') return result;
                while (true)
                {
                    Space(ref p); int valueStart = p; Skip(ref p, 0); result.Add(new Slice(valueStart, p)); Space(ref p);
                    if (p < text.Length && text[p] == ']') return result;
                    Need(ref p, ',');
                }
            }

            string ReadString(ref int p)
            {
                Need(ref p, '"'); var b = new StringBuilder();
                while (p < text.Length)
                {
                    char c = text[p++];
                    if (c == '"') return b.ToString();
                    if (c < 32) throw new ArgumentException("Caractère de contrôle JSON.");
                    if (c != '\\') { b.Append(c); continue; }
                    if (p >= text.Length) break;
                    char escaped = text[p++];
                    switch (escaped)
                    {
                        case '"': case '\\': case '/': b.Append(escaped); break;
                        case 'b': b.Append('\b'); break; case 'f': b.Append('\f'); break;
                        case 'n': b.Append('\n'); break; case 'r': b.Append('\r'); break; case 't': b.Append('\t'); break;
                        case 'u':
                            if (p + 4 > text.Length || !ushort.TryParse(text.Substring(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code)) throw new ArgumentException("Échappement Unicode invalide.");
                            b.Append((char)code); p += 4; break;
                        default: throw new ArgumentException("Échappement JSON invalide.");
                    }
                }
                throw new ArgumentException("Chaîne JSON incomplète.");
            }

            void Skip(ref int p, int depth)
            {
                if (depth > 64) throw new ArgumentException("JSON trop imbriqué.");
                Space(ref p); if (p >= text.Length) throw new ArgumentException("JSON incomplet.");
                char c = text[p];
                if (c == '"') { ReadString(ref p); return; }
                if (c == '{')
                {
                    p++; Space(ref p); if (p < text.Length && text[p] == '}') { p++; return; }
                    while (true) { ReadString(ref p); Need(ref p, ':'); Skip(ref p, depth + 1); Space(ref p); if (p < text.Length && text[p] == '}') { p++; return; } Need(ref p, ','); }
                }
                if (c == '[')
                {
                    p++; Space(ref p); if (p < text.Length && text[p] == ']') { p++; return; }
                    while (true) { Skip(ref p, depth + 1); Space(ref p); if (p < text.Length && text[p] == ']') { p++; return; } Need(ref p, ','); }
                }
                int start = p;
                while (p < text.Length && !char.IsWhiteSpace(text[p]) && text[p] != ',' && text[p] != '}' && text[p] != ']') p++;
                if (p == start) throw new ArgumentException("Valeur JSON invalide.");
            }
        }
    }
}
