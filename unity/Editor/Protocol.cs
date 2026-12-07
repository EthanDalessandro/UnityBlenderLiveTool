using System;

namespace BlenderUnityLive.Editor
{
    [Serializable]
    public sealed class SyncMessage
    {
        public int protocol = 1;
        public string type = "sync";
        public string source = "unity";
        public string session;
        public int live;
        public int progressive;
        public int unityInit;
        public string initialSource;
        public int previewCamera;
        public int binaryMesh;
        public float[] viewPosition;
        public float[] viewRotation;
        public float viewDistance;
        public float viewFov;
        public float viewOrthoSize;
        public bool viewOrthographic;
        public string phase;
        public int meshTotal;
        public bool previewEnabled;
        public bool previewShm;
        public string previewFormat;
        public string previewShmName;
        public int previewShmOffset;
        public int previewWidth;
        public int previewHeight;
        public int previewFps;
        public int previewQuality;
        public string frame;
        public string sceneId;
        public string sceneName;
        public string status;
        public bool resume;
        public bool modal;
        public string resumeSession;
        public int sequence;
        public int received;
        public bool full;
        public ObjectRecord[] objects;
        public string[] deleted;
        // Latency probe: Blender's clock is echoed untouched; Unity only adds its own durations.
        public double stamp;
        public float unityWait;
        public float unityRender;
        public float unityReadback;
        [NonSerialized] internal long arrived;
    }

    [Serializable]
    public sealed class ObjectRecord
    {
        public string id;
        public string name;
        public string kind;
        public string parentId;
        public string[] fields;
        public string meshRef;
        public string meshData;
        public string materialRef;
        public float[] position;
        public float[] rotation;
        public float[] scale;
        public bool visible = true;
        public MeshRecord mesh;
        public MaterialRecord[] materials;
        public LightRecord light;
        public CameraRecord camera;
    }

    [Serializable]
    public sealed class MeshRecord
    {
        public float[] vertices;
        public float[] normals;
        public float[] uv;
        public SubmeshRecord[] submeshes;
    }

    [Serializable]
    public sealed class SubmeshRecord { public int[] triangles; }

    [Serializable]
    public sealed class MaterialRecord
    {
        public string name;
        public float[] color;
        public float metallic;
        public float roughness = .5f;
    }

    [Serializable]
    public sealed class LightRecord
    {
        public string type;
        public float[] color;
        public float energy;
        public float range = 10;
        public float spotAngle = 45;
    }

    [Serializable]
    public sealed class CameraRecord
    {
        public bool orthographic;
        public float fov = 50;
        public float orthoSize = 5;
        public float near = .1f;
        public float far = 1000;
    }

    public sealed class RecordState
    {
        public ObjectRecord Record;
        public string Geometry;
        internal LiveLinkObject Marker;

        internal bool HasSameMetadata(RecordState other)
        {
            var a = Record;
            var b = other.Record;
            return a.name == b.name && a.kind == b.kind && a.parentId == b.parentId && a.visible == b.visible &&
                SameFloats(a.position, b.position) && SameFloats(a.rotation, b.rotation) && SameFloats(a.scale, b.scale) &&
                SameCamera(a.camera, b.camera) && SameLight(a.light, b.light);
        }

        internal string[] ChangedFields(RecordState other, bool geometry, bool materials)
        {
            var a = Record;
            var b = other?.Record;
            if (b == null) return null;
            var fields = new System.Collections.Generic.List<string>();
            if (a.name != b.name) fields.Add("name");
            if (a.kind != b.kind) fields.Add("kind");
            if (a.parentId != b.parentId) fields.Add("parentId");
            if (!SameFloats(a.position, b.position)) fields.Add("position");
            if (!SameFloats(a.rotation, b.rotation)) fields.Add("rotation");
            if (!SameFloats(a.scale, b.scale)) fields.Add("scale");
            if (a.visible != b.visible) fields.Add("visible");
            if (!SameCamera(a.camera, b.camera)) fields.Add("camera");
            if (!SameLight(a.light, b.light)) fields.Add("light");
            if (geometry) fields.Add("mesh");
            if (materials) fields.Add("materials");
            return fields.ToArray();
        }

        internal bool HasSameMaterials(RecordState other)
        {
            var a = Record.materials;
            var b = other.Record.materials;
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                MaterialRecord ma = a[i], mb = b[i];
                if (ReferenceEquals(ma, mb)) continue;
                if (ma == null || mb == null || ma.name != mb.name || ma.metallic != mb.metallic ||
                    ma.roughness != mb.roughness || !SameFloats(ma.color, mb.color)) return false;
            }
            return true;
        }

        static bool SameFloats(float[] a, float[] b) => a.AsSpan().SequenceEqual(b.AsSpan());

        static bool SameCamera(CameraRecord a, CameraRecord b) => ReferenceEquals(a, b) ||
            (a != null && b != null && a.orthographic == b.orthographic && a.fov == b.fov &&
             a.orthoSize == b.orthoSize && a.near == b.near && a.far == b.far);

        static bool SameLight(LightRecord a, LightRecord b) => ReferenceEquals(a, b) ||
            (a != null && b != null && a.type == b.type && SameFloats(a.color, b.color) &&
             a.energy == b.energy && a.range == b.range && a.spotAngle == b.spotAngle);
    }
}
