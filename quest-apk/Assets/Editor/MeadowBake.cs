using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace ABPlayer.Editor
{
    // Editor-only. Rebuild in place so the prefab references and sector culling survive.
    public static class MeadowBake
    {
        const string Grass = "Assets/Environments/MistMeadow/Art/";
        const string Wheat = "Assets/Environments/MistMeadowWheat/Art/";

        [MenuItem("ABPlayer/Environments/Bake opaque meadows")]
        public static void Bake()
        {
            var probe = new GameObject("Terrain probe", typeof(MeshCollider));
            probe.hideFlags = HideFlags.HideAndDontSave;
            try
            {
                var terrain = probe.GetComponent<MeshCollider>();
                terrain.sharedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(Grass + "MeadowGround.asset");
                BakeSector(terrain, -1);
                terrain.sharedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(Wheat + "WheatGround.asset");
                for (int s = 0; s < 8; s++) BakeSector(terrain, s);
            }
            finally { Object.DestroyImmediate(probe); }
            AssetDatabase.SaveAssets();
            VirtualEnvironmentSetup.RenderMeadows();
        }

        static void BakeSector(MeshCollider ground, int sector)
        {
            bool wheat = sector >= 0;
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(wheat
                ? Wheat + $"WheatSector_{sector}.asset" : Grass + "MeadowBlades.asset");
            var rng = new System.Random(713 + sector);
            float Sample() => (float)rng.NextDouble();
            var points = new List<Vector3>();
            var colors = new List<Color32>();
            var uv = new List<Vector2>();
            var indices = new List<int>();

            // Emit near-to-far for Adreno Early-Z while spanning deep into mid-field mist
            // so higher viewpoints never look down onto a bald ring.
            int count = wheat ? 1850 : 10000;
            float rMin = wheat ? 0.78f : 0.70f;
            float radialPow = wheat ? 1.36f : 1.42f;
            for (int i = 0; i < count; i++)
            {
                float angle = (wheat ? (sector + Sample()) / 8f : Sample()) * 2f * Mathf.PI;
                // Stagger the outer silhouette in broad organic patches so no ring outlines the field.
                float reach = wheat
                    ? 28f + 3.5f * Mathf.Sin(5f * angle) + 2.2f * Mathf.Sin(13f * angle)
                    : 21f + 2.6f * Mathf.Sin(5f * angle) + 1.6f * Mathf.Sin(13f * angle);
                float u = (i + Sample()) / count;
                float r = Mathf.Lerp(rMin, reach, Mathf.Pow(u, radialPow));
                var root = new Vector3(Mathf.Sin(angle) * r, 10f, Mathf.Cos(angle) * r);
                if (!ground.Raycast(new Ray(root, Vector3.down), out var hit, 20f))
                    throw new System.InvalidOperationException($"Missing ground at {root}");
                root = hit.point - Vector3.up * 0.03f;

                // Keep immediate near-seat blades ankle/knee-high so nothing ever rises in front of
                // the floating UI panel (~1.15m ahead), while leaving soft ground cover near feet.
                float seatClear = wheat
                    ? Mathf.Lerp(0.36f, 1.0f, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.78f, 3.0f, r)))
                    : Mathf.Lerp(0.52f, 1.0f, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.70f, 2.2f, r)));
                float fade = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(wheat ? 0.72f : 0.68f, 1f, r / reach));
                float height = (wheat ? 0.82f : 0.62f) * (0.70f + 0.52f * Sample()) * seatClear;
                float shade = Sample();
                float yaw = Sample() * 6.283185f;
                int blades = (wheat && r < 9.0f) ? 4 : 3;
                float yawStep = (2f * Mathf.PI) / blades;
                float distWidthScale = wheat ? Mathf.Min(1f + r * 0.16f, 4.6f) : Mathf.Min(1f + r * 0.18f, 4.8f);

                for (int j = 0; j < blades; j++)
                {
                    yaw += yawStep + (Sample() - 0.5f) * 0.55f;
                    var axis = new Vector3(Mathf.Cos(yaw), 0f, Mathf.Sin(yaw));
                    var side = Vector3.Cross(Vector3.up, axis);
                    bool ear = wheat && j == 0 && r > 1.35f && Sample() < 0.56f;
                    float length = height * (ear ? 1.14f : 0.60f + 0.46f * Sample()) * (0.48f + 0.52f * fade);
                    float width = (wheat ? (0.0056f + 0.0048f * Sample()) : (0.0074f + 0.0082f * Sample()))
                        * distWidthScale * (0.58f + 0.42f * fade);
                    var origin = root + axis * (0.11f * Sample());
                    var lean = axis * (ear ? (0.14f + 0.22f * Sample()) : (0.24f + 0.46f * Sample()));
                    Color32 tint = new Color(Sample(), shade, Sample(), ear ? 1f : 0f);
                    int start = points.Count;
                    void Vertex(float t, float offset)
                    {
                        points.Add(origin + (Vector3.up * t + lean * (t * t)) * length + side * offset);
                        colors.Add(tint);
                        uv.Add(new Vector2(t, length));
                    }
                    void Triangle(int a, int b, int c)
                    {
                        indices.Add(start + a);
                        indices.Add(start + b);
                        indices.Add(start + c);
                    }
                    bool detailedEar = ear && r < 11.0f;
                    bool curvedBlade = !ear && r < (wheat ? 3.6f : 2.5f);
                    float baseWidth = detailedEar ? 0.0048f * Mathf.Min(1f + r * 0.08f, 1.9f) : width;
                    Vertex(0f, -baseWidth);
                    Vertex(0f, baseWidth);
                    if (detailedEar || curvedBlade)
                    {
                        float mid = detailedEar ? 0.70f : 0.52f;
                        float neck = detailedEar ? baseWidth * 0.85f : width * 0.68f;
                        Vertex(mid, -neck);
                        Vertex(mid, neck);
                        Triangle(0, 1, 2);
                        Triangle(2, 1, 3);
                        if (detailedEar)
                        {
                            float earHalf = 0.0115f * Mathf.Min(1f + r * 0.09f, 2.2f);
                            Vertex(0.84f, -earHalf);
                            Vertex(0.84f, earHalf);
                            Vertex(1f, 0f);
                            Triangle(2, 3, 4);
                            Triangle(4, 3, 5);
                            Triangle(4, 5, 6);
                        }
                        else { Vertex(1f, 0f); Triangle(2, 3, 4); }
                    }
                    else { Vertex(1f, 0f); Triangle(0, 1, 2); }
                }
            }
            if ((wheat && points.Count >= 65535) || indices.Count / 3 > (wheat ? 14500 : 42000))
                throw new System.InvalidOperationException(mesh.name + $" exceeds the near field budget ({points.Count}v / {indices.Count / 3}t)");
            mesh.Clear(false);
            mesh.indexFormat = points.Count >= 65535
                ? UnityEngine.Rendering.IndexFormat.UInt32
                : UnityEngine.Rendering.IndexFormat.UInt16;
            mesh.SetVertices(points);
            mesh.SetColors(colors);
            mesh.SetUVs(0, uv);
            mesh.SetTriangles(indices, 0);
            var bounds = mesh.bounds;
            bounds.Expand(wheat ? 1.8f : .35f);
            mesh.bounds = bounds;
            EditorUtility.SetDirty(mesh);
            Debug.Log($"{mesh.name}: {points.Count} vertices, {indices.Count / 3} triangles");
        }
    }
}
