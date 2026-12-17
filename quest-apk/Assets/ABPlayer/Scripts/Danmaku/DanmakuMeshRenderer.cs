using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TextCore;
using UnityEngine.TextCore.LowLevel;

namespace ABPlayer
{
    /// <summary>
    /// Single-Mesh Batched SDF Danmaku Renderer rendered directly into the stereo eye buffer:
    /// ZERO uGUI Canvas, ZERO extra OVROverlay slots, ZERO offscreen 4xMSAA RenderTextures.
    /// Supports 1-2 DrawCalls total (Submesh 0 = baked 3,500-char Static DanmakuFont, Submesh 1 = dynamic
    /// 32pt 2048x2048 fallback from CatalogChinese.otf), both Flat Above-Screen and Curved Pano Sky-Band
    /// projections, renderQueue 2950 (strictly behind SharedOVROverlayCanvas holeMaterial at 3000+),
    /// and zero per-frame managed allocation during steady scrolling.
    /// </summary>
    public sealed class DanmakuMeshRenderer : IDisposable
    {
        public const int DanmakuRenderQueue = 2950;
        const int BubbleRenderQueue = DanmakuRenderQueue - 1;
        const int MaxLinesPerBubble = 3;
        const float WingInwardCantDeg = 10f;
        const float PanoRadiusMeters = 2.15f;
        const float PanoInnerAzimuthDeg = 25f;
        const float PanoWingSpanDeg = 22f;

        struct BubbleLineSpan
        {
            public int Start;
            public int Length;
            public float WidthMeters;
            public bool AppendEllipsis;
        }

        readonly GameObject rootObject;
        readonly MeshFilter meshFilter;
        readonly MeshRenderer meshRenderer;
        readonly Mesh mesh;

        readonly GameObject bubbleObject;
        readonly MeshFilter bubbleMeshFilter;
        readonly MeshRenderer bubbleMeshRenderer;
        readonly Mesh bubbleMesh;
        Material bubbleMaterial;
        static Texture2D sharedBubbleTexture;

        TMP_FontAsset primaryFont;
        TMP_FontAsset dynamicFallbackFont;
        Material primaryMaterial;
        Material fallbackMaterial;
        Material[] singleMaterialArray;
        Material[] fallbackOnlyMaterialArray;
        Material[] dualMaterialArray;
        int boundMaterialMode; // 0=none, 1=primaryOnly, 2=fallbackOnly, 3=dual
        Texture primaryAtlasRef;
        Texture fallbackAtlasRef;
        bool initialized;

        readonly HashSet<uint> missingGlyphs = new();
        readonly char[] prewarmSingleChar = new char[1];
        readonly List<ActiveDanmaku> wingItemsScratch = new(32);
        readonly BubbleLineSpan[] lineSpansScratch = new BubbleLineSpan[MaxLinesPerBubble];

        // Pre-allocated dynamic mesh buffers (zero per-frame GC allocation).
        readonly List<Vector3> vertices = new(4096);
        readonly List<Vector3> normals = new(4096);
        readonly List<Vector4> uv0s = new(4096);
        readonly List<Color32> colors = new(4096);
        readonly List<int> indicesSub0 = new(6144);
        readonly List<int> indicesSub1 = new(2048);

        readonly List<Vector3> bubbleVertices = new(1024);
        readonly List<Vector2> bubbleUvs = new(1024);
        readonly List<Color32> bubbleColors = new(1024);
        readonly List<int> bubbleIndices = new(3456);

        public Transform Transform => rootObject ? rootObject.transform : null;
        public bool Visible => rootObject && rootObject.activeSelf;
        public int ActiveDrawCallCount
        {
            get
            {
                if (!Visible || vertices.Count == 0) return 0;
                int textCalls = boundMaterialMode == 3 ? 2 : (boundMaterialMode > 0 ? 1 : 0);
                int bubbleCalls = bubbleVertices.Count > 0 && bubbleMaterial ? 1 : 0;
                return textCalls + bubbleCalls;
            }
        }
        public int ActiveQuadCount => vertices.Count / 4;
        public int ActiveBubbleCount => bubbleVertices.Count / 16;
        public TMP_FontAsset PrimaryFont => primaryFont;
        public TMP_FontAsset DynamicFallbackFont => dynamicFallbackFont;
        public Material PrimaryMaterial => primaryMaterial;

        public DanmakuMeshRenderer(Transform parent)
        {
            rootObject = new GameObject("ABPlayer Danmaku Mesh");
            rootObject.layer = 0;
            if (parent)
                rootObject.transform.SetParent(parent, false);
            rootObject.transform.localPosition = Vector3.zero;
            rootObject.transform.localRotation = Quaternion.identity;
            rootObject.transform.localScale = Vector3.one;

            mesh = new Mesh
            {
                name = "ABPlayer Danmaku Batched SDF",
                indexFormat = IndexFormat.UInt32,
                hideFlags = HideFlags.DontSave
            };
            mesh.MarkDynamic();

            meshFilter = rootObject.AddComponent<MeshFilter>();
            meshFilter.sharedMesh = mesh;

            meshRenderer = rootObject.AddComponent<MeshRenderer>();
            meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            meshRenderer.lightProbeUsage = LightProbeUsage.Off;
            meshRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            meshRenderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            meshRenderer.allowOcclusionWhenDynamic = false;

            bubbleObject = new GameObject("ABPlayer Danmaku Bubbles");
            bubbleObject.layer = 0;
            bubbleObject.transform.SetParent(rootObject.transform, false);
            bubbleObject.transform.localPosition = Vector3.zero;
            bubbleObject.transform.localRotation = Quaternion.identity;
            bubbleObject.transform.localScale = Vector3.one;

            bubbleMesh = new Mesh
            {
                name = "ABPlayer Danmaku Bubble NineSlice",
                indexFormat = IndexFormat.UInt32,
                hideFlags = HideFlags.DontSave
            };
            bubbleMesh.MarkDynamic();

            bubbleMeshFilter = bubbleObject.AddComponent<MeshFilter>();
            bubbleMeshFilter.sharedMesh = bubbleMesh;

            bubbleMeshRenderer = bubbleObject.AddComponent<MeshRenderer>();
            bubbleMeshRenderer.shadowCastingMode = ShadowCastingMode.Off;
            bubbleMeshRenderer.receiveShadows = false;
            bubbleMeshRenderer.lightProbeUsage = LightProbeUsage.Off;
            bubbleMeshRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            bubbleMeshRenderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            bubbleMeshRenderer.allowOcclusionWhenDynamic = false;

            rootObject.SetActive(false);
        }

        public void EnsureFontsLoaded()
        {
            if (initialized) return;
            initialized = true;

            primaryFont = Resources.Load<TMP_FontAsset>("DanmakuFont");
            if (!primaryFont)
                primaryFont = CatalogAppearance.Active ? CatalogAppearance.Active.textFont : null;
            if (!primaryFont)
                primaryFont = TMP_Settings.defaultFontAsset;

            if (primaryFont)
            {
                primaryFont.ReadFontAssetDefinition();
                primaryMaterial = CreateSdfMaterial(primaryFont, "Danmaku SDF Primary");
                primaryAtlasRef = primaryFont.atlasTexture;
            }

            var chineseFace = Resources.Load<Font>("CatalogChinese");
            if (chineseFace)
            {
                dynamicFallbackFont = TMP_FontAsset.CreateFontAsset(
                    chineseFace, 32, 4, GlyphRenderMode.SDFAA, 2048, 2048,
                    AtlasPopulationMode.Dynamic, false);
                if (dynamicFallbackFont)
                {
                    dynamicFallbackFont.name = "DanmakuDynamicFallback (runtime)";
                    dynamicFallbackFont.hideFlags = HideFlags.DontSave;
                    if (dynamicFallbackFont.material)
                        dynamicFallbackFont.material.hideFlags = HideFlags.DontSave;
                    if (dynamicFallbackFont.atlasTextures != null)
                    {
                        for (int i = 0; i < dynamicFallbackFont.atlasTextures.Length; i++)
                            if (dynamicFallbackFont.atlasTextures[i])
                                dynamicFallbackFont.atlasTextures[i].hideFlags = HideFlags.DontSave;
                    }
                    fallbackMaterial = CreateSdfMaterial(dynamicFallbackFont, "Danmaku SDF Fallback");
                    fallbackAtlasRef = dynamicFallbackFont.atlasTexture;
                }
            }

            if (primaryMaterial)
                singleMaterialArray = new[] { primaryMaterial };
            if (fallbackMaterial)
                fallbackOnlyMaterialArray = new[] { fallbackMaterial };
            if (primaryMaterial && fallbackMaterial)
                dualMaterialArray = new[] { primaryMaterial, fallbackMaterial };
            else if (fallbackMaterial && !primaryMaterial)
                singleMaterialArray = fallbackOnlyMaterialArray;

            EnsureBubbleMaterial();
        }

        void EnsureBubbleMaterial()
        {
            if (bubbleMaterial) return;
            Shader bubbleShader = Shader.Find("Sprites/Default");
            if (!bubbleShader)
                bubbleShader = Canvas.GetDefaultCanvasMaterial() ? Canvas.GetDefaultCanvasMaterial().shader : Shader.Find("UI/Default");
            if (!bubbleShader) return;

            bubbleMaterial = new Material(bubbleShader)
            {
                name = "Danmaku Translucent Bubble",
                hideFlags = HideFlags.DontSave,
                mainTexture = GetOrCreateBubbleTexture(),
                renderQueue = BubbleRenderQueue
            };
            if (bubbleMeshRenderer)
                bubbleMeshRenderer.sharedMaterial = bubbleMaterial;
        }

        static Texture2D GetOrCreateBubbleTexture()
        {
            if (sharedBubbleTexture) return sharedBubbleTexture;
            const int S = 64;
            const float halfInner = 11f;
            const float radius = 18.5f;
            var pixels = new Color32[S * S];
            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 q = new Vector2(Mathf.Abs(x + 0.5f - 32f) - halfInner, Mathf.Abs(y + 0.5f - 32f) - halfInner);
                float sdf = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f)).magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - radius;
                float coverage = Mathf.Clamp01(0.5f - sdf * 0.85f);
                // Translucent frosted dark interior + subtle glass rim highlight so each WeChat-style message bubble stands apart cleanly.
                float rim = Mathf.Clamp01(1f - Mathf.Abs(sdf + 0.85f) / 1.45f) * 0.55f;
                float r = Mathf.Lerp(20f / 255f, 118f / 255f, rim);
                float g = Mathf.Lerp(26f / 255f, 138f / 255f, rim);
                float b = Mathf.Lerp(34f / 255f, 166f / 255f, rim);
                float a = Mathf.Lerp(0.46f, 0.66f, rim) * coverage;
                pixels[y * S + x] = new Color32(
                    (byte)Mathf.RoundToInt(r * 255f),
                    (byte)Mathf.RoundToInt(g * 255f),
                    (byte)Mathf.RoundToInt(b * 255f),
                    (byte)Mathf.RoundToInt(a * 255f));
            }
            sharedBubbleTexture = new Texture2D(S, S, TextureFormat.RGBA32, false)
            {
                name = "DanmakuBubbleNineSlice",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            sharedBubbleTexture.SetPixels32(pixels);
            sharedBubbleTexture.Apply(false, true);
            return sharedBubbleTexture;
        }

        static Material CreateSdfMaterial(TMP_FontAsset font, string matName)
        {
            Shader shader = font && font.material ? font.material.shader : null;
            if (!shader)
                shader = Shader.Find("TextMeshPro/Mobile/Distance Field");
            if (!shader)
                return null;

            var mat = new Material(shader)
            {
                name = matName,
                hideFlags = HideFlags.DontSave,
                renderQueue = DanmakuRenderQueue
            };
            SyncMaterialProperties(mat, font);
            return mat;
        }

        static void SyncMaterialProperties(Material mat, TMP_FontAsset font)
        {
            if (!mat || !font) return;
#if !UNITY_EDITOR
            if (font.atlasTexture)
            {
                font.atlasTexture.anisoLevel = 4;
                font.atlasTexture.mipMapBias = -0.25f;
            }
#else
            if (font.atlasTexture && (font.hideFlags & HideFlags.DontSave) != 0)
            {
                font.atlasTexture.anisoLevel = 4;
                font.atlasTexture.mipMapBias = -0.25f;
            }
#endif
            mat.mainTexture = font.atlasTexture;
            mat.SetFloat("_TextureWidth", Mathf.Max(1, font.atlasWidth));
            mat.SetFloat("_TextureHeight", Mathf.Max(1, font.atlasHeight));
            mat.SetFloat("_GradientScale", Mathf.Max(1f, font.atlasPadding + 1f));
            mat.SetFloat("_ScaleX", 1f);
            mat.SetFloat("_ScaleY", 1f);
            mat.SetFloat("_ScaleRatioA", 1f);
            mat.SetFloat("_ScaleRatioB", 1f);
            mat.SetFloat("_ScaleRatioC", 1f);
            mat.SetFloat("_PerspectiveFilter", 0.875f);
            mat.SetFloat("_Sharpness", 0.28f);
            mat.SetFloat("_WeightNormal", 0.03f);
            mat.SetFloat("_WeightBold", 0.20f);
            mat.SetColor("_FaceColor", Color.white);
            mat.SetFloat("_FaceDilate", 0.02f);
            mat.EnableKeyword("OUTLINE_ON");
            mat.SetColor("_OutlineColor", new Color(0f, 0f, 0f, 0.90f));
            mat.SetFloat("_OutlineWidth", 0.14f);
            mat.SetFloat("_OutlineSoftness", 0.0f);
            mat.SetFloat("_CullMode", 0f);
            mat.renderQueue = DanmakuRenderQueue;
        }

        public bool HasGlyphLoaded(char ch)
        {
            EnsureFontsLoaded();
            uint code = ch;
            if (primaryFont && primaryFont.characterLookupTable != null && primaryFont.characterLookupTable.ContainsKey(code))
                return true;
            if (dynamicFallbackFont && dynamicFallbackFont.characterLookupTable != null && dynamicFallbackFont.characterLookupTable.ContainsKey(code))
                return true;
            return missingGlyphs.Contains(code);
        }

        /// <summary>
        /// Rasterizes at most <paramref name="maxPerFrame"/> missing characters into the dynamic fallback atlas
        /// ahead of the playback clock so runtime scrolling never stalls on rare CJK glyphs.
        /// </summary>
        public int TryPrewarmGlyphs(Queue<char> pendingChars, int maxPerFrame = 3)
        {
            if (pendingChars == null || pendingChars.Count == 0 || maxPerFrame <= 0)
                return 0;
            EnsureFontsLoaded();
            if (!dynamicFallbackFont)
                return 0;

            int processed = 0;
            while (pendingChars.Count > 0 && processed < maxPerFrame)
            {
                char ch = pendingChars.Dequeue();
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                    continue;
                uint code = ch;
                if (HasGlyphLoaded(ch))
                    continue;

                prewarmSingleChar[0] = ch;
                string single = new string(prewarmSingleChar);
                bool added = dynamicFallbackFont.TryAddCharacters(single, out string missing);
                if (!added || !string.IsNullOrEmpty(missing))
                    missingGlyphs.Add(code);
                processed++;
            }

            if (processed > 0)
                SyncAtlasReferences();
            return processed;
        }

        /// <summary>
        /// Synchronous helper used for small synthetic test batches (e.g. PlayMode verification).
        /// </summary>
        public void PrewarmStringImmediate(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            EnsureFontsLoaded();
            if (!dynamicFallbackFont) return;
            var batch = new System.Text.StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (!char.IsWhiteSpace(c) && !char.IsControl(c) && !HasGlyphLoaded(c))
                    batch.Append(c);
            }
            if (batch.Length == 0) return;
            dynamicFallbackFont.TryAddCharacters(batch.ToString(), out string missing);
            if (!string.IsNullOrEmpty(missing))
            {
                for (int i = 0; i < missing.Length; i++)
                    missingGlyphs.Add(missing[i]);
            }
            SyncAtlasReferences();
        }

        void SyncAtlasReferences()
        {
            if (primaryFont && primaryMaterial && primaryFont.atlasTexture != primaryAtlasRef)
            {
                primaryAtlasRef = primaryFont.atlasTexture;
                SyncMaterialProperties(primaryMaterial, primaryFont);
            }
            if (dynamicFallbackFont && fallbackMaterial && dynamicFallbackFont.atlasTexture != fallbackAtlasRef)
            {
                fallbackAtlasRef = dynamicFallbackFont.atlasTexture;
                SyncMaterialProperties(fallbackMaterial, dynamicFallbackFont);
            }
        }

        public float MeasureNormalizedWidth(string text, float fontSizeMult, float baseRowHeightMeters, float wingWidthMeters)
        {
            if (string.IsNullOrEmpty(text) || wingWidthMeters <= 1e-4f)
                return 0.02f;
            EnsureFontsLoaded();

            float glyphHeightMeters = ComputeGlyphHeightMeters(baseRowHeightMeters, fontSizeMult);
            return MeasureRawTextMeters(text, glyphHeightMeters) / wingWidthMeters;
        }

        static float ComputeGlyphHeightMeters(float baseRowHeightMeters, float fontSizeMult) =>
            Mathf.Max(0.011f, baseRowHeightMeters * 0.72f * Mathf.Clamp(fontSizeMult, 0.35f, 2.0f));

        float MeasureRawTextMeters(string text, float glyphHeightMeters)
        {
            float totalMeters = 0f;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == ' ')
                {
                    totalMeters += glyphHeightMeters * 0.34f;
                    continue;
                }
                if (TryResolveGlyph(ch, out _, out var font, out var glyph))
                {
                    float ptSize = Mathf.Max(1f, font.faceInfo.pointSize);
                    float scale = glyphHeightMeters / ptSize;
                    totalMeters += glyph.metrics.horizontalAdvance * scale;
                }
                else
                {
                    totalMeters += glyphHeightMeters * (ch <= 0x7F ? 0.56f : 1.0f);
                }
            }
            return totalMeters;
        }

        bool TryResolveGlyph(char ch, out int submesh, out TMP_FontAsset font, out Glyph glyph)
        {
            uint code = ch;
            if (primaryFont && primaryFont.characterLookupTable != null &&
                primaryFont.characterLookupTable.TryGetValue(code, out var primaryChar) &&
                primaryFont.glyphLookupTable != null &&
                primaryFont.glyphLookupTable.TryGetValue(primaryChar.glyphIndex, out glyph) &&
                glyph.atlasIndex == 0)
            {
                submesh = 0;
                font = primaryFont;
                return true;
            }

            if (dynamicFallbackFont && dynamicFallbackFont.characterLookupTable != null &&
                dynamicFallbackFont.characterLookupTable.TryGetValue(code, out var fbChar) &&
                dynamicFallbackFont.glyphLookupTable != null &&
                dynamicFallbackFont.glyphLookupTable.TryGetValue(fbChar.glyphIndex, out glyph) &&
                glyph.atlasIndex == 0)
            {
                submesh = primaryMaterial ? 1 : 0;
                font = dynamicFallbackFont;
                return true;
            }

            submesh = 0;
            font = null;
            glyph = null;
            return false;
        }

        public void SetVisible(bool visible)
        {
            if (rootObject && rootObject.activeSelf != visible)
                rootObject.SetActive(visible);
        }

        public void ClearMesh()
        {
            if (mesh)
            {
                mesh.Clear();
                vertices.Clear();
                normals.Clear();
                uv0s.Clear();
                colors.Clear();
                indicesSub0.Clear();
                indicesSub1.Clear();
            }
            if (bubbleMesh)
            {
                bubbleMesh.Clear();
                bubbleVertices.Clear();
                bubbleUvs.Clear();
                bubbleColors.Clear();
                bubbleIndices.Clear();
            }
            SetVisible(false);
        }

        float MeasureCharAdvanceMeters(char ch, float glyphHeightMeters)
        {
            if (ch == ' ' || ch == '\t')
                return glyphHeightMeters * 0.34f;
            if (TryResolveGlyph(ch, out _, out var font, out var glyph))
            {
                float ptSize = Mathf.Max(1f, font.faceInfo.pointSize);
                return glyph.metrics.horizontalAdvance * (glyphHeightMeters / ptSize);
            }
            return glyphHeightMeters * (ch <= 0x7F ? 0.56f : 1.0f);
        }

        int LayoutBubbleLines(string text, float glyphHeightMeters, float maxInnerWidthMeters, out float maxLineWidthMeters)
        {
            maxLineWidthMeters = 0f;
            if (string.IsNullOrEmpty(text)) return 0;

            int lineCount = 0;
            int lineStart = 0;
            float lineWidth = 0f;
            float ellipsisWidth = glyphHeightMeters * 0.92f;

            int i = 0;
            while (i < text.Length && lineCount < MaxLinesPerBubble)
            {
                char ch = text[i];
                if (ch == '\r') { i++; continue; }
                if (ch == '\n')
                {
                    lineSpansScratch[lineCount] = new BubbleLineSpan
                    {
                        Start = lineStart,
                        Length = i - lineStart,
                        WidthMeters = lineWidth,
                        AppendEllipsis = false
                    };
                    if (lineWidth > maxLineWidthMeters) maxLineWidthMeters = lineWidth;
                    lineCount++;
                    i++;
                    lineStart = i;
                    lineWidth = 0f;
                    continue;
                }

                float adv = MeasureCharAdvanceMeters(ch, glyphHeightMeters);
                bool isLastAllowedLine = lineCount == MaxLinesPerBubble - 1;
                float limit = (isLastAllowedLine && i + 1 < text.Length)
                    ? Mathf.Max(glyphHeightMeters * 2f, maxInnerWidthMeters - ellipsisWidth * 0.65f)
                    : maxInnerWidthMeters;

                if (lineWidth + adv > limit && i > lineStart)
                {
                    if (isLastAllowedLine)
                    {
                        float withEllipsis = Mathf.Min(maxInnerWidthMeters, lineWidth + ellipsisWidth);
                        lineSpansScratch[lineCount] = new BubbleLineSpan
                        {
                            Start = lineStart,
                            Length = i - lineStart,
                            WidthMeters = withEllipsis,
                            AppendEllipsis = true
                        };
                        if (withEllipsis > maxLineWidthMeters) maxLineWidthMeters = withEllipsis;
                        return lineCount + 1;
                    }

                    lineSpansScratch[lineCount] = new BubbleLineSpan
                    {
                        Start = lineStart,
                        Length = i - lineStart,
                        WidthMeters = lineWidth,
                        AppendEllipsis = false
                    };
                    if (lineWidth > maxLineWidthMeters) maxLineWidthMeters = lineWidth;
                    lineCount++;
                    lineStart = i;
                    lineWidth = 0f;
                    continue;
                }

                lineWidth += adv;
                i++;
            }

            if (lineStart < text.Length && lineCount < MaxLinesPerBubble)
            {
                lineSpansScratch[lineCount] = new BubbleLineSpan
                {
                    Start = lineStart,
                    Length = text.Length - lineStart,
                    WidthMeters = lineWidth,
                    AppendEllipsis = false
                };
                if (lineWidth > maxLineWidthMeters) maxLineWidthMeters = lineWidth;
                lineCount++;
            }

            return lineCount;
        }

        void AppendBubbleNineSlice(
            bool rightWing,
            float innerEdgeOffsetMeters,
            float xMin,
            float xMax,
            float yMin,
            float yMax,
            float cornerRadiusMeters,
            float alpha,
            float cosCant,
            float sinCant,
            bool curved,
            float wingWidthMeters,
            float wingBottomOffsetMeters,
            float wingHeightMeters,
            float innerAzRad,
            float wingAzSpanRad,
            float minElevRad,
            float elevSpanRad)
        {
            float w = xMax - xMin;
            float h = yMax - yMin;
            if (w <= 1e-4f || h <= 1e-4f || alpha <= 0.01f) return;

            float r = Mathf.Min(cornerRadiusMeters, Mathf.Min(w, h) * 0.48f);
            float xs0 = xMin, xs1 = xMin + r, xs2 = xMax - r, xs3 = xMax;
            float ys0 = yMin, ys1 = yMin + r, ys2 = yMax - r, ys3 = yMax;
            const float u1 = 20f / 64f, u2 = 44f / 64f;

            int baseVert = bubbleVertices.Count;
            byte aByte = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * 255f), 0, 255);
            var col = new Color32(255, 255, 255, aByte);

            // Slight offset behind the glyph plane along wing normal prevents Z-fighting in stereo eye buffers.
            const float backMeters = 0.0018f;
            Vector3 backOffset = rightWing
                ? new Vector3(sinCant * backMeters, 0f, cosCant * backMeters)
                : new Vector3(-sinCant * backMeters, 0f, cosCant * backMeters);

            for (int iy = 0; iy < 4; iy++)
            {
                float py = iy == 0 ? ys0 : iy == 1 ? ys1 : iy == 2 ? ys2 : ys3;
                float vy = iy == 0 ? 0f : iy == 1 ? u1 : iy == 2 ? u2 : 1f;
                for (int ix = 0; ix < 4; ix++)
                {
                    float px = ix == 0 ? xs0 : ix == 1 ? xs1 : ix == 2 ? xs2 : xs3;
                    float ux = ix == 0 ? 0f : ix == 1 ? u1 : ix == 2 ? u2 : 1f;
                    Vector3 pos;
                    if (!curved)
                    {
                        pos = MapWingPoint(rightWing, innerEdgeOffsetMeters, px, py, cosCant, sinCant) + backOffset;
                    }
                    else
                    {
                        float frac = Mathf.Clamp(px / wingWidthMeters, -1f, 1f);
                        float theta = (rightWing ? innerAzRad : -innerAzRad) + frac * wingAzSpanRad;
                        float normY = (py - wingBottomOffsetMeters) / Mathf.Max(0.05f, wingHeightMeters);
                        float phi = minElevRad + normY * elevSpanRad;
                        pos = ArcPoint(PanoRadiusMeters + 0.004f, theta, phi);
                    }
                    bubbleVertices.Add(pos);
                    bubbleUvs.Add(new Vector2(ux, vy));
                    bubbleColors.Add(col);
                }
            }

            for (int gy = 0; gy < 3; gy++)
            for (int gx = 0; gx < 3; gx++)
            {
                int bl = baseVert + gy * 4 + gx;
                int br = bl + 1;
                int tl = bl + 4;
                int tr = tl + 1;
                bubbleIndices.Add(bl);
                bubbleIndices.Add(tl);
                bubbleIndices.Add(tr);
                bubbleIndices.Add(bl);
                bubbleIndices.Add(tr);
                bubbleIndices.Add(br);
            }
        }

        void EmitGlyphQuad(
            char ch,
            bool rightWing,
            float innerEdgeOffsetMeters,
            ref float cursorX,
            float baselineY,
            float glyphHeightMeters,
            Color32 baseRgb,
            byte alphaByte,
            float cosCant,
            float sinCant,
            bool curved,
            float wingWidthMeters,
            float wingBottomOffsetMeters,
            float wingHeightMeters,
            float innerAzRad,
            float wingAzSpanRad,
            float minElevRad,
            float elevSpanRad)
        {
            if (ch == ' ' || ch == '\t')
            {
                cursorX += glyphHeightMeters * 0.34f;
                return;
            }
            if (!TryResolveGlyph(ch, out int submesh, out var font, out var glyph))
            {
                cursorX += glyphHeightMeters * (ch <= 0x7F ? 0.56f : 1.0f);
                return;
            }

            float ptSize = Mathf.Max(1f, font.faceInfo.pointSize);
            float scale = glyphHeightMeters / ptSize;
            var metrics = glyph.metrics;
            var rect = glyph.glyphRect;
            float advance = metrics.horizontalAdvance * scale;
            if (rect.width <= 0 || rect.height <= 0)
            {
                cursorX += advance;
                return;
            }

            float padTexels = Mathf.Min(font.atlasPadding * 0.60f, 2.2f);
            float padWorld = padTexels * scale;
            float x0 = cursorX + metrics.horizontalBearingX * scale - padWorld;
            float x1 = x0 + metrics.width * scale + padWorld * 2f;
            float y1 = baselineY + metrics.horizontalBearingY * scale + padWorld;
            float y0 = y1 - metrics.height * scale - padWorld * 2f;
            cursorX += advance;

            float invAtlasW = 1f / Mathf.Max(1, font.atlasWidth);
            float invAtlasH = 1f / Mathf.Max(1, font.atlasHeight);
            float u0 = Mathf.Clamp01((rect.x - padTexels) * invAtlasW);
            float v0 = Mathf.Clamp01((rect.y - padTexels) * invAtlasH);
            float u1 = Mathf.Clamp01((rect.x + rect.width + padTexels) * invAtlasW);
            float v1 = Mathf.Clamp01((rect.y + rect.height + padTexels) * invAtlasH);

            var col = new Color32(baseRgb.r, baseRgb.g, baseRgb.b, alphaByte);
            int baseVert = vertices.Count;
            if (!curved)
            {
                Vector3 pBL = MapWingPoint(rightWing, innerEdgeOffsetMeters, x0, y0, cosCant, sinCant);
                Vector3 pTL = MapWingPoint(rightWing, innerEdgeOffsetMeters, x0, y1, cosCant, sinCant);
                Vector3 pTR = MapWingPoint(rightWing, innerEdgeOffsetMeters, x1, y1, cosCant, sinCant);
                Vector3 pBR = MapWingPoint(rightWing, innerEdgeOffsetMeters, x1, y0, cosCant, sinCant);

                vertices.Add(pBL);
                vertices.Add(pTL);
                vertices.Add(pTR);
                vertices.Add(pBR);

                Vector3 n = rightWing
                    ? new Vector3(-sinCant, 0f, -cosCant)
                    : new Vector3(sinCant, 0f, -cosCant);
                normals.Add(n);
                normals.Add(n);
                normals.Add(n);
                normals.Add(n);
            }
            else
            {
                float frac0 = Mathf.Clamp(x0 / wingWidthMeters, -1f, 1f);
                float frac1 = Mathf.Clamp(x1 / wingWidthMeters, -1f, 1f);
                float baseTheta = rightWing ? innerAzRad : -innerAzRad;
                float theta0 = baseTheta + frac0 * wingAzSpanRad;
                float theta1 = baseTheta + frac1 * wingAzSpanRad;
                float normY0 = (y0 - wingBottomOffsetMeters) / Mathf.Max(0.05f, wingHeightMeters);
                float normY1 = (y1 - wingBottomOffsetMeters) / Mathf.Max(0.05f, wingHeightMeters);
                float phi0 = minElevRad + normY0 * elevSpanRad;
                float phi1 = minElevRad + normY1 * elevSpanRad;

                Vector3 pBL = ArcPoint(PanoRadiusMeters, theta0, phi0);
                Vector3 pTL = ArcPoint(PanoRadiusMeters, theta0, phi1);
                Vector3 pTR = ArcPoint(PanoRadiusMeters, theta1, phi1);
                Vector3 pBR = ArcPoint(PanoRadiusMeters, theta1, phi0);

                vertices.Add(pBL);
                vertices.Add(pTL);
                vertices.Add(pTR);
                vertices.Add(pBR);

                normals.Add(-pBL.normalized);
                normals.Add(-pTL.normalized);
                normals.Add(-pTR.normalized);
                normals.Add(-pBR.normalized);
            }

            uv0s.Add(new Vector4(u0, v0, 0f, scale));
            uv0s.Add(new Vector4(u0, v1, 0f, scale));
            uv0s.Add(new Vector4(u1, v1, 0f, scale));
            uv0s.Add(new Vector4(u1, v0, 0f, scale));

            colors.Add(col);
            colors.Add(col);
            colors.Add(col);
            colors.Add(col);

            var triList = submesh == 0 ? indicesSub0 : indicesSub1;
            triList.Add(baseVert);
            triList.Add(baseVert + 1);
            triList.Add(baseVert + 2);
            triList.Add(baseVert);
            triList.Add(baseVert + 2);
            triList.Add(baseVert + 3);
        }

        /// <summary>
        /// Rebuilds the batched single-mesh geometry for dual-wing live-stream danmaku
        /// flanking the left and right edges of the screen (canted slightly toward the viewer)
        /// or curved peripheral wings in VR180/VR360 Pano mode.
        /// </summary>
        public void RebuildMesh(
            IReadOnlyList<ActiveDanmaku> items,
            int laneCount,
            float wingWidthMeters,
            float baseRowHeightMeters,
            float innerEdgeOffsetMeters,
            float wingBottomOffsetMeters,
            float fontSizeScale,
            bool curved,
            float panoMinElevDeg = -8f,
            float panoMaxElevDeg = 14f)
        {
            if (items == null || items.Count == 0 || laneCount <= 0 || wingWidthMeters <= 1e-4f || baseRowHeightMeters <= 1e-4f)
            {
                ClearMesh();
                return;
            }

            EnsureFontsLoaded();
            if (!primaryMaterial && !fallbackMaterial)
            {
                ClearMesh();
                return;
            }
            SyncAtlasReferences();

            vertices.Clear();
            normals.Clear();
            uv0s.Clear();
            colors.Clear();
            indicesSub0.Clear();
            indicesSub1.Clear();
            bubbleVertices.Clear();
            bubbleUvs.Clear();
            bubbleColors.Clear();
            bubbleIndices.Clear();

            float scaleClamp = Mathf.Clamp(fontSizeScale, 0.35f, 2.0f);
            float baseBubblePitch = baseRowHeightMeters * 1.48f * scaleClamp;
            float maxWingStackMeters = Mathf.Max(baseBubblePitch * 1.5f, laneCount * baseBubblePitch * 1.25f);
            float wingHeightMeters = maxWingStackMeters;
            float cantRad = WingInwardCantDeg * Mathf.Deg2Rad;
            float cosCant = Mathf.Cos(cantRad);
            float sinCant = Mathf.Sin(cantRad);

            float innerAzRad = PanoInnerAzimuthDeg * Mathf.Deg2Rad;
            float wingAzSpanRad = PanoWingSpanDeg * Mathf.Deg2Rad;
            float minElevRad = panoMinElevDeg * Mathf.Deg2Rad;
            float maxElevRad = panoMaxElevDeg * Mathf.Deg2Rad;
            float elevSpanRad = Mathf.Max(0.08f, maxElevRad - minElevRad);

            // Stack bubbles bottom-up independently on Left wing (side 0) and Right wing (side 1) so 1..3 line bubbles never collide.
            for (int side = 0; side <= 1; side++)
            {
                wingItemsScratch.Clear();
                for (int i = 0; i < items.Count; i++)
                {
                    var cand = items[i];
                    if (cand != null && cand.Side == side && !string.IsNullOrEmpty(cand.Text) && cand.Alpha > 0.01f)
                        wingItemsScratch.Add(cand);
                }
                if (wingItemsScratch.Count == 0)
                    continue;

                // Insertion sort by LaneIndex ascending (0 = bottom newest, 1..N = older bubbles pushed upward).
                for (int i = 1; i < wingItemsScratch.Count; i++)
                {
                    var keyItem = wingItemsScratch[i];
                    int j = i - 1;
                    while (j >= 0 && wingItemsScratch[j].LaneIndex > keyItem.LaneIndex)
                    {
                        wingItemsScratch[j + 1] = wingItemsScratch[j];
                        j--;
                    }
                    wingItemsScratch[j + 1] = keyItem;
                }

                bool rightWing = side != 0;
                float runningBottomY = wingBottomOffsetMeters;
                bool baseSlideApplied = false;

                for (int k = 0; k < wingItemsScratch.Count; k++)
                {
                    var item = wingItemsScratch[k];
                    float glyphH = ComputeGlyphHeightMeters(baseRowHeightMeters, item.FontSize);
                    float padX = glyphH * 0.54f;
                    float padY = glyphH * 0.36f;
                    float lineStep = glyphH * 1.30f;
                    float bubbleGap = glyphH * 0.36f;
                    float maxInnerW = Mathf.Max(glyphH * 3.5f, wingWidthMeters - padX * 2f);

                    int lineCount = LayoutBubbleLines(item.Text, glyphH, maxInnerW, out float innerTextW);
                    if (lineCount <= 0) continue;

                    innerTextW = Mathf.Clamp(innerTextW, glyphH * 1.1f, maxInnerW);
                    float bubbleW = Mathf.Min(wingWidthMeters, innerTextW + padX * 2f);
                    float innerTextH = glyphH + (lineCount - 1) * lineStep;
                    float bubbleH = innerTextH + padY * 2f;

                    if (!baseSlideApplied)
                    {
                        baseSlideApplied = true;
                        float slideFrac = Mathf.Clamp(item.VisualSlot - item.LaneIndex, -1.1f, 0.5f);
                        runningBottomY += slideFrac * (bubbleH + bubbleGap) * 0.72f;
                    }

                    float bubbleY0 = runningBottomY;
                    float bubbleY1 = bubbleY0 + bubbleH;
                    runningBottomY = bubbleY1 + bubbleGap;

                    float heightFromBase = bubbleY0 - wingBottomOffsetMeters;
                    float topFadeStart = maxWingStackMeters * 0.76f;
                    float stackFade = heightFromBase <= topFadeStart
                        ? 1f
                        : Mathf.Clamp01(1f - (heightFromBase - topFadeStart) / Mathf.Max(0.06f, maxWingStackMeters * 0.34f));
                    float finalAlpha = Mathf.Clamp01(item.Alpha) * stackFade;
                    if (finalAlpha <= 0.01f) continue;

                    float bubbleX0 = rightWing ? 0f : -bubbleW;
                    float bubbleX1 = rightWing ? bubbleW : 0f;

                    if (bubbleMaterial)
                    {
                        AppendBubbleNineSlice(
                            rightWing, innerEdgeOffsetMeters,
                            bubbleX0, bubbleX1, bubbleY0, bubbleY1,
                            glyphH * 0.62f, finalAlpha,
                            cosCant, sinCant, curved,
                            wingWidthMeters, wingBottomOffsetMeters, wingHeightMeters,
                            innerAzRad, wingAzSpanRad, minElevRad, elevSpanRad);
                    }

                    byte alphaByte = (byte)Mathf.Clamp(Mathf.RoundToInt(finalAlpha * 255f), 0, 255);
                    float textStartX = bubbleX0 + padX;
                    float topLineBaselineY = bubbleY1 - padY - glyphH * 0.80f;

                    for (int ln = 0; ln < lineCount; ln++)
                    {
                        var span = lineSpansScratch[ln];
                        float cursorX = textStartX;
                        float baselineY = topLineBaselineY - ln * lineStep;
                        int end = span.Start + span.Length;
                        for (int c = span.Start; c < end; c++)
                        {
                            EmitGlyphQuad(
                                item.Text[c], rightWing, innerEdgeOffsetMeters,
                                ref cursorX, baselineY, glyphH,
                                item.Color, alphaByte,
                                cosCant, sinCant, curved,
                                wingWidthMeters, wingBottomOffsetMeters, wingHeightMeters,
                                innerAzRad, wingAzSpanRad, minElevRad, elevSpanRad);
                        }
                        if (span.AppendEllipsis)
                        {
                            EmitGlyphQuad(
                                '…', rightWing, innerEdgeOffsetMeters,
                                ref cursorX, baselineY, glyphH,
                                item.Color, alphaByte,
                                cosCant, sinCant, curved,
                                wingWidthMeters, wingBottomOffsetMeters, wingHeightMeters,
                                innerAzRad, wingAzSpanRad, minElevRad, elevSpanRad);
                        }
                    }
                }
            }

            if (vertices.Count == 0)
            {
                ClearMesh();
                return;
            }

            float totalSpanX = (innerEdgeOffsetMeters + wingWidthMeters) * 2f + 0.5f;
            var meshBounds = curved
                ? new Bounds(new Vector3(0f, 0.2f, PanoRadiusMeters), new Vector3(5.5f, 3.0f, 3.0f))
                : new Bounds(Vector3.zero, new Vector3(totalSpanX, wingHeightMeters * 2f + 0.8f, 0.8f));
            UploadTextMesh(meshBounds);

            if (bubbleMesh)
            {
                bubbleMesh.Clear();
                if (bubbleVertices.Count > 0 && bubbleMaterial)
                {
                    bubbleMesh.SetVertices(bubbleVertices);
                    bubbleMesh.SetUVs(0, bubbleUvs);
                    bubbleMesh.SetColors(bubbleColors);
                    bubbleMesh.SetTriangles(bubbleIndices, 0, false);
                    bubbleMesh.bounds = meshBounds;
                    if (bubbleObject && !bubbleObject.activeSelf) bubbleObject.SetActive(true);
                }
                else if (bubbleObject && bubbleObject.activeSelf)
                {
                    bubbleObject.SetActive(false);
                }
            }
            SetVisible(true);
        }

        /// <summary>
        /// Rebuilds single-mesh SDF geometry for classic Z-floated overlay danmaku
        /// (horizontal scroll + centered top/bottom fixed, zero bubble backing, CPU-clipped to exact horizontal bounds)
        /// on either a flat screen-parallel plane or a forward curved pano arc.
        /// </summary>
        public void RebuildOverlayMesh(
            IReadOnlyList<ActiveDanmaku> items,
            int laneCount,
            float bandWidthMeters,
            float lanePitchMeters,
            float baseRowHeightMeters,
            float topYOffsetMeters,
            bool curved,
            float panoRadiusMeters = PanoRadiusMeters,
            float panoHalfAzimuthDeg = 36f,
            float panoMinElevDeg = 0f,
            float panoMaxElevDeg = 24f)
        {
            if (items == null || items.Count == 0 || laneCount <= 0 ||
                bandWidthMeters <= 1e-4f || lanePitchMeters <= 1e-4f || baseRowHeightMeters <= 1e-4f)
            {
                ClearMesh();
                return;
            }

            EnsureFontsLoaded();
            if (!primaryMaterial && !fallbackMaterial)
            {
                ClearMesh();
                return;
            }
            SyncAtlasReferences();

            vertices.Clear();
            normals.Clear();
            uv0s.Clear();
            colors.Clear();
            indicesSub0.Clear();
            indicesSub1.Clear();

            // Classic overlay mode renders outlined text only (zero bubble quads / draw calls).
            if (bubbleMesh && bubbleVertices.Count > 0)
                bubbleMesh.Clear();
            bubbleVertices.Clear();
            bubbleUvs.Clear();
            bubbleColors.Clear();
            bubbleIndices.Clear();
            if (bubbleObject && bubbleObject.activeSelf)
                bubbleObject.SetActive(false);

            float halfBandW = bandWidthMeters * 0.5f;
            float clipMinX = -halfBandW;
            float clipMaxX = halfBandW;
            float edgeFadeW = Mathf.Max(0.015f, bandWidthMeters * 0.025f);
            float bandHeightMeters = Mathf.Max(lanePitchMeters, laneCount * lanePitchMeters);
            float bottomYOffsetMeters = topYOffsetMeters - bandHeightMeters;

            float halfAzRad = panoHalfAzimuthDeg * Mathf.Deg2Rad;
            float minElevRad = panoMinElevDeg * Mathf.Deg2Rad;
            float maxElevRad = panoMaxElevDeg * Mathf.Deg2Rad;
            float elevSpanRad = Mathf.Max(0.08f, maxElevRad - minElevRad);

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null || string.IsNullOrEmpty(item.Text) || item.Alpha <= 0.01f)
                    continue;

                float glyphH = ComputeGlyphHeightMeters(baseRowHeightMeters, item.FontSize);
                float laneCenterY = topYOffsetMeters - (item.LaneIndex + 0.5f) * lanePitchMeters;
                float baselineY = laneCenterY - glyphH * 0.34f;

                float cursorX;
                if (item.IsScroll)
                {
                    cursorX = (item.X - 0.5f) * bandWidthMeters;
                }
                else
                {
                    float measuredW = MeasureRawTextMeters(item.Text, glyphH);
                    cursorX = -measuredW * 0.5f;
                }

                float itemAlpha = Mathf.Clamp01(item.Alpha);
                string text = item.Text;
                for (int c = 0; c < text.Length; c++)
                {
                    char ch = text[c];
                    if (ch == '\r' || ch == '\n') continue;
                    EmitOverlayGlyphQuad(
                        ch, ref cursorX, baselineY, glyphH,
                        item.Color, itemAlpha,
                        clipMinX, clipMaxX, edgeFadeW,
                        curved, halfBandW, bottomYOffsetMeters, bandHeightMeters,
                        panoRadiusMeters, halfAzRad, minElevRad, elevSpanRad);
                }
            }

            if (vertices.Count == 0)
            {
                ClearMesh();
                return;
            }

            var meshBounds = curved
                ? new Bounds(new Vector3(0f, 0.2f, panoRadiusMeters), new Vector3(5.5f, 3.2f, 3.2f))
                : new Bounds(
                    new Vector3(0f, topYOffsetMeters - bandHeightMeters * 0.5f, 0f),
                    new Vector3(bandWidthMeters + 0.4f, bandHeightMeters + 0.4f, 0.4f));
            UploadTextMesh(meshBounds);
            SetVisible(true);
        }

        void EmitOverlayGlyphQuad(
            char ch,
            ref float cursorX,
            float baselineY,
            float glyphHeightMeters,
            Color32 baseRgb,
            float itemAlpha,
            float clipMinX,
            float clipMaxX,
            float edgeFadeW,
            bool curved,
            float halfBandW,
            float bottomYOffsetMeters,
            float bandHeightMeters,
            float panoRadiusMeters,
            float halfAzRad,
            float minElevRad,
            float elevSpanRad)
        {
            if (ch == ' ' || ch == '\t')
            {
                cursorX += glyphHeightMeters * 0.34f;
                return;
            }
            if (!TryResolveGlyph(ch, out int submesh, out var font, out var glyph))
            {
                cursorX += glyphHeightMeters * (ch <= 0x7F ? 0.56f : 1.0f);
                return;
            }

            float ptSize = Mathf.Max(1f, font.faceInfo.pointSize);
            float scale = glyphHeightMeters / ptSize;
            var metrics = glyph.metrics;
            var rect = glyph.glyphRect;
            float advance = metrics.horizontalAdvance * scale;
            if (rect.width <= 0 || rect.height <= 0)
            {
                cursorX += advance;
                return;
            }

            float padTexels = Mathf.Min(font.atlasPadding * 0.60f, 2.2f);
            float padWorld = padTexels * scale;
            float x0 = cursorX + metrics.horizontalBearingX * scale - padWorld;
            float x1 = x0 + metrics.width * scale + padWorld * 2f;
            float y1 = baselineY + metrics.horizontalBearingY * scale + padWorld;
            float y0 = y1 - metrics.height * scale - padWorld * 2f;
            cursorX += advance;

            // Exact horizontal clip against screen/arc boundaries (0 extra shader variants).
            if (x1 <= clipMinX || x0 >= clipMaxX || x1 <= x0 + 1e-6f)
                return;

            float invAtlasW = 1f / Mathf.Max(1, font.atlasWidth);
            float invAtlasH = 1f / Mathf.Max(1, font.atlasHeight);
            float u0 = Mathf.Clamp01((rect.x - padTexels) * invAtlasW);
            float v0 = Mathf.Clamp01((rect.y - padTexels) * invAtlasH);
            float u1 = Mathf.Clamp01((rect.x + rect.width + padTexels) * invAtlasW);
            float v1 = Mathf.Clamp01((rect.y + rect.height + padTexels) * invAtlasH);

            float origSpanX = x1 - x0;
            if (x0 < clipMinX)
            {
                float t = (clipMinX - x0) / origSpanX;
                u0 = Mathf.Lerp(u0, u1, t);
                x0 = clipMinX;
            }
            if (x1 > clipMaxX)
            {
                float t = (clipMaxX - x0) / Mathf.Max(1e-6f, x1 - x0);
                u1 = Mathf.Lerp(u0, u1, t);
                x1 = clipMaxX;
            }

            // Soft horizontal edge feathering so scrolling glyphs enter/exit cleanly.
            float midX = 0.5f * (x0 + x1);
            float edgeDist = Mathf.Min(midX - clipMinX, clipMaxX - midX);
            float edgeAlpha = edgeFadeW > 1e-4f ? Mathf.Clamp01(edgeDist / edgeFadeW) : 1f;
            byte alphaByte = (byte)Mathf.Clamp(Mathf.RoundToInt(itemAlpha * edgeAlpha * 255f), 0, 255);
            if (alphaByte <= 2) return;

            var col = new Color32(baseRgb.r, baseRgb.g, baseRgb.b, alphaByte);
            int baseVert = vertices.Count;
            if (!curved)
            {
                vertices.Add(new Vector3(x0, y0, 0f));
                vertices.Add(new Vector3(x0, y1, 0f));
                vertices.Add(new Vector3(x1, y1, 0f));
                vertices.Add(new Vector3(x1, y0, 0f));

                var n = new Vector3(0f, 0f, -1f);
                normals.Add(n);
                normals.Add(n);
                normals.Add(n);
                normals.Add(n);
            }
            else
            {
                float invHalfW = 1f / Mathf.Max(1e-4f, halfBandW);
                float theta0 = Mathf.Clamp(x0 * invHalfW, -1f, 1f) * halfAzRad;
                float theta1 = Mathf.Clamp(x1 * invHalfW, -1f, 1f) * halfAzRad;
                float invBandH = 1f / Mathf.Max(0.05f, bandHeightMeters);
                float phi0 = minElevRad + (y0 - bottomYOffsetMeters) * invBandH * elevSpanRad;
                float phi1 = minElevRad + (y1 - bottomYOffsetMeters) * invBandH * elevSpanRad;

                Vector3 pBL = ArcPoint(panoRadiusMeters, theta0, phi0);
                Vector3 pTL = ArcPoint(panoRadiusMeters, theta0, phi1);
                Vector3 pTR = ArcPoint(panoRadiusMeters, theta1, phi1);
                Vector3 pBR = ArcPoint(panoRadiusMeters, theta1, phi0);

                vertices.Add(pBL);
                vertices.Add(pTL);
                vertices.Add(pTR);
                vertices.Add(pBR);

                normals.Add(-pBL.normalized);
                normals.Add(-pTL.normalized);
                normals.Add(-pTR.normalized);
                normals.Add(-pBR.normalized);
            }

            uv0s.Add(new Vector4(u0, v0, 0f, scale));
            uv0s.Add(new Vector4(u0, v1, 0f, scale));
            uv0s.Add(new Vector4(u1, v1, 0f, scale));
            uv0s.Add(new Vector4(u1, v0, 0f, scale));

            colors.Add(col);
            colors.Add(col);
            colors.Add(col);
            colors.Add(col);

            var triList = submesh == 0 ? indicesSub0 : indicesSub1;
            triList.Add(baseVert);
            triList.Add(baseVert + 1);
            triList.Add(baseVert + 2);
            triList.Add(baseVert);
            triList.Add(baseVert + 2);
            triList.Add(baseVert + 3);
        }

        void UploadTextMesh(Bounds meshBounds)
        {
            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uv0s);
            mesh.SetColors(colors);

            bool hasSub0 = indicesSub0.Count > 0;
            bool hasSub1 = indicesSub1.Count > 0;
            if (hasSub0 && hasSub1 && dualMaterialArray != null)
            {
                mesh.subMeshCount = 2;
                mesh.SetTriangles(indicesSub0, 0, false);
                mesh.SetTriangles(indicesSub1, 1, false);
                if (boundMaterialMode != 3)
                {
                    meshRenderer.sharedMaterials = dualMaterialArray;
                    boundMaterialMode = 3;
                }
            }
            else if (hasSub1 && !hasSub0 && fallbackOnlyMaterialArray != null)
            {
                mesh.subMeshCount = 1;
                mesh.SetTriangles(indicesSub1, 0, false);
                if (boundMaterialMode != 2)
                {
                    meshRenderer.sharedMaterials = fallbackOnlyMaterialArray;
                    boundMaterialMode = 2;
                }
            }
            else
            {
                mesh.subMeshCount = 1;
                mesh.SetTriangles(hasSub0 ? indicesSub0 : indicesSub1, 0, false);
                if (boundMaterialMode != 1)
                {
                    meshRenderer.sharedMaterials = singleMaterialArray;
                    boundMaterialMode = 1;
                }
            }

            mesh.bounds = meshBounds;
        }

        static Vector3 MapWingPoint(bool rightWing, float innerEdgeOffset, float localX, float y, float cosCant, float sinCant)
        {
            if (rightWing)
            {
                float d = Mathf.Max(0f, localX);
                return new Vector3(innerEdgeOffset + d * cosCant, y, -d * sinCant);
            }
            else
            {
                float d = Mathf.Max(0f, -localX);
                return new Vector3(-innerEdgeOffset - d * cosCant, y, -d * sinCant);
            }
        }

        static Vector3 ArcPoint(float radius, float thetaRad, float phiRad)
        {
            float cPhi = Mathf.Cos(phiRad);
            float sPhi = Mathf.Sin(phiRad);
            float sTh = Mathf.Sin(thetaRad);
            float cTh = Mathf.Cos(thetaRad);
            return new Vector3(radius * cPhi * sTh, radius * sPhi, radius * cPhi * cTh);
        }

        public void Dispose()
        {
            if (mesh)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(mesh);
                else UnityEngine.Object.DestroyImmediate(mesh);
            }
            if (bubbleMesh)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(bubbleMesh);
                else UnityEngine.Object.DestroyImmediate(bubbleMesh);
            }
            if (bubbleMaterial)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(bubbleMaterial);
                else UnityEngine.Object.DestroyImmediate(bubbleMaterial);
            }
            if (primaryMaterial)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(primaryMaterial);
                else UnityEngine.Object.DestroyImmediate(primaryMaterial);
            }
            if (fallbackMaterial)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(fallbackMaterial);
                else UnityEngine.Object.DestroyImmediate(fallbackMaterial);
            }
            if (dynamicFallbackFont)
            {
                if (dynamicFallbackFont.atlasTextures != null)
                {
                    for (int i = 0; i < dynamicFallbackFont.atlasTextures.Length; i++)
                    {
                        var tex = dynamicFallbackFont.atlasTextures[i];
                        if (!tex) continue;
                        if (Application.isPlaying) UnityEngine.Object.Destroy(tex);
                        else UnityEngine.Object.DestroyImmediate(tex);
                    }
                }
                if (dynamicFallbackFont.material)
                {
                    if (Application.isPlaying) UnityEngine.Object.Destroy(dynamicFallbackFont.material);
                    else UnityEngine.Object.DestroyImmediate(dynamicFallbackFont.material);
                }
                if (Application.isPlaying) UnityEngine.Object.Destroy(dynamicFallbackFont);
                else UnityEngine.Object.DestroyImmediate(dynamicFallbackFont);
            }
            if (rootObject)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(rootObject);
                else UnityEngine.Object.DestroyImmediate(rootObject);
            }
        }
    }
}
