using System;
using System.IO;
using System.IO.Compression;

namespace BlenderUnityLive.Editor
{
    // This decoder runs on the transport thread and has no editor dependencies.
    internal static class ProgressiveMesh
    {
        const int MaxFloats = 6_000_000;
        const int MaxIndexBytes = 48 * 1024 * 1024;

        internal static string Encode(MeshRecord mesh)
        {
            if (mesh == null || !BitConverter.IsLittleEndian) return null;
            float[] vertices = mesh.vertices ?? Array.Empty<float>();
            float[] normals = mesh.normals ?? Array.Empty<float>();
            float[] uv = mesh.uv ?? Array.Empty<float>();
            SubmeshRecord[] submeshes = mesh.submeshes ?? Array.Empty<SubmeshRecord>();
            using var stream = new MemoryStream();
            using (var deflate = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true))
            using (var writer = new BinaryWriter(deflate))
            {
                writer.Write(vertices.Length);
                writer.Write(normals.Length);
                writer.Write(uv.Length);
                writer.Write(submeshes.Length);
                WriteValues(writer, vertices);
                WriteValues(writer, normals);
                WriteValues(writer, uv);
                foreach (var submesh in submeshes)
                {
                    int[] triangles = submesh?.triangles ?? Array.Empty<int>();
                    writer.Write(triangles.Length);
                    WriteValues(writer, triangles);
                }
            }
            return Convert.ToBase64String(stream.GetBuffer(), 0, checked((int)stream.Length));
        }

        static void WriteValues(BinaryWriter writer, Array values)
        {
            if (values == null || values.Length == 0) return;
            int size = checked(values.Length * 4);
            var bytes = new byte[size];
            Buffer.BlockCopy(values, 0, bytes, 0, size);
            writer.Write(bytes, 0, size);
        }

        internal static MeshRecord Decode(string encoded, ref int budget)
        {
            if (string.IsNullOrEmpty(encoded) || encoded.Length > LocalTransport.MaxFrameBytes || !BitConverter.IsLittleEndian)
                throw new InvalidDataException("Charge de géométrie invalide.");
            using var stream = new MemoryStream(Convert.FromBase64String(encoded), writable: false);
            using var deflate = new DeflateStream(stream, CompressionMode.Decompress);
            using var reader = new BinaryReader(deflate);
            int vertices = Count(reader, MaxFloats);
            int normals = Count(reader, MaxFloats);
            int uv = Count(reader, MaxFloats);
            int submeshes = Count(reader, 256);
            if (vertices % 3 != 0 || (normals != 0 && normals != vertices) || (uv != 0 && uv != vertices / 3 * 2))
                throw new InvalidDataException("Attributs de maillage incompatibles.");
            UseBudget(ref budget, checked((vertices + normals + uv) * 4));
            var result = new MeshRecord
            {
                vertices = Values<float>(reader, vertices), normals = Values<float>(reader, normals),
                uv = Values<float>(reader, uv), submeshes = new SubmeshRecord[submeshes]
            };
            int indicesLeft = MaxIndexBytes / sizeof(int);
            for (int i = 0; i < submeshes; i++)
            {
                int count = Count(reader, indicesLeft);
                if (count % 3 != 0) throw new InvalidDataException("Nombre d’indices invalide.");
                UseBudget(ref budget, checked(count * 4));
                result.submeshes[i] = new SubmeshRecord { triangles = Values<int>(reader, count) };
                indicesLeft -= count;
            }
            if (deflate.ReadByte() != -1) throw new InvalidDataException("Données de maillage excédentaires.");
            return result;
        }

        static void UseBudget(ref int budget, int bytes)
        {
            if (bytes > budget) throw new InvalidDataException("Lot de maillages trop volumineux.");
            budget -= bytes;
        }

        static int Count(BinaryReader reader, int limit)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > limit) throw new InvalidDataException("Maillage trop volumineux ou incomplet.");
            return count;
        }

        static T[] Values<T>(BinaryReader reader, int count) where T : struct
        {
            int size = checked(count * 4);
            var data = reader.ReadBytes(size);
            if (data.Length != size) throw new EndOfStreamException("Maillage incomplet.");
            var result = new T[count];
            Buffer.BlockCopy(data, 0, result, 0, size);
            return result;
        }
    }
}
