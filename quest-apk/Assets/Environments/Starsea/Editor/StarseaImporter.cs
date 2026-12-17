using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer.Editor
{
    // Tools/Starsea/export.py writes SEA1. Tools/Emberlake/camp.py adds a detail map in SEA2.
    [ScriptedImporter(1, "abshow")]
    public sealed class StarseaImporter : ScriptedImporter
    {
        public override void OnImportAsset(AssetImportContext ctx)
        {
            using var file = File.OpenRead(ctx.assetPath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var input = new BinaryReader(gzip);
            uint magic = input.ReadUInt32();
            bool detailMaps = magic == 0x32414553;
            if (!detailMaps && magic != 0x31414553) throw new InvalidDataException(ctx.assetPath);
            int groups = input.ReadInt32();
            if (groups <= 0 || groups > 32) throw new InvalidDataException("Invalid batch count");
            var pos = new List<Vector3>();
            var colors = new List<Color32>();
            var uv = new List<Vector2>();
            var cues = new List<Vector4>();
            var indices = new int[groups][];
            string folder = Path.GetDirectoryName(ctx.assetPath).Replace('\\','/') + "/";
            string venue = Path.GetFileNameWithoutExtension(ctx.assetPath);
            string shaderPath = folder+venue+".shader";
            ctx.DependsOnArtifact(shaderPath);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
            if (!shader) throw new InvalidDataException("Missing shader: "+shaderPath);
            Texture2D ReadMap(string fileName)
            {
                if (fileName != Path.GetFileName(fileName)) throw new InvalidDataException(fileName);
                ctx.DependsOnArtifact(folder+fileName);
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folder+fileName);
                if (!tex) throw new InvalidDataException(fileName);
                return tex;
            }
            for (int s=0; s<groups; s++)
            {
                bool blended = input.ReadBoolean();
                int style = input.ReadByte();
                string map = input.ReadString();
                var mat = new Material(shader) { name = "Batch"+s.ToString("D2"), renderQueue = blended ? 2650 : 2000 };
                mat.SetFloat("_Add",blended ? 1 : 0);
                mat.SetFloat("_Write",blended ? 0 : 1);
                mat.SetFloat("_Style",style);
                if (map.Length > 0) mat.mainTexture = ReadMap(map);
                if (detailMaps)
                {
                    string detail = input.ReadString();
                    if (detail.Length > 0) mat.SetTexture("_Detail", ReadMap(detail));
                    // Static sky glints must sit behind the forest and needles.
                    if (style == 8) mat.renderQueue = 2580;
                    if (style == 5 || style == 9)
                    {
                        mat.renderQueue = style == 5 ? 2600 : 2610;
                        mat.SetFloat("_Add",(float)BlendMode.OneMinusSrcAlpha);
                    }
                }
                ctx.AddObjectToAsset(mat.name,mat);
                int n=input.ReadInt32(), count=input.ReadInt32(), start=pos.Count;
                if (n<=0 || n>300000-start || count<=0 || count>900000 || count%3!=0)
                    throw new InvalidDataException("Invalid geometry counts");
                for (int j=0;j<n;j++)
                {
                    pos.Add(new Vector3(input.ReadSingle(),input.ReadSingle(),input.ReadSingle()));
                    colors.Add(new Color32(input.ReadByte(),input.ReadByte(),input.ReadByte(),input.ReadByte()));
                    uv.Add(new Vector2(input.ReadSingle(),input.ReadSingle()));
                    cues.Add(new Vector4(input.ReadSingle(),input.ReadSingle(),input.ReadSingle(),input.ReadSingle()));
                }
                indices[s]=new int[count];
                for (int j=0;j<count;j++)
                {
                    int i=input.ReadInt32();
                    if ((uint)i>=(uint)n) throw new InvalidDataException("Bad vertex index");
                    indices[s][j]=start+i;
                }
            }
            var mesh=new Mesh { name=venue, indexFormat=pos.Count < 65536 ? IndexFormat.UInt16 : IndexFormat.UInt32 };
            mesh.SetVertices(pos);
            mesh.SetColors(colors);
            mesh.SetUVs(0,uv);
            mesh.SetUVs(1,cues);
            mesh.subMeshCount=groups;
            for (int s=0;s<groups;s++) mesh.SetTriangles(indices[s],s,false);
            mesh.RecalculateBounds();
            var bounds=mesh.bounds;
            bounds.Expand(new Vector3(.5f,5,.5f));
            mesh.bounds=bounds;
            mesh.UploadMeshData(true);
            ctx.AddObjectToAsset("Arena",mesh);
            ctx.SetMainObject(mesh);
        }
    }
}
