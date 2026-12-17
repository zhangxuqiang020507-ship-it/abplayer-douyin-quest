using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    internal sealed class CatalogRail
    {
        readonly struct RailEntry
        {
            public readonly string Route, Name;
            public readonly int AtlasSlot;
            public RailEntry(string route, string name, int atlasSlot) { Route = route; Name = name; AtlasSlot = atlasSlot; }
        }

        // Atlas "CatalogNavigation" has 5 horizontal slots; indices 0, 2, 3, 4 map to B站, 本地, 任务, 设置.
        // Slot 1 is intentionally unused (legacy removed source) to keep UV indices stable.
        static readonly RailEntry[] DefaultEntries =
        {
            new("bilibili", "B站", 0),
            new("douyin", "抖音", -1),
            new(AvmFolderBrowser.Tab, "PC 文件夹", -1),
            new("local", "AVM 片匣", 2),
            new("tasks", "任务", 3),
            new("settings", "设置", 4),
        };

        readonly CatalogHomeView home;
        readonly Canvas canvas;
        readonly List<RailEntry> entries = new();
        RectTransform[] itemRects;
        ButtonHoverAlphaEffect[] effects;
        Image[] stripes;
        float[] currentCenters;
        bool[] entryVisible;
        TMP_Text tip, count;
        RectTransform rail, tipRoot, badge;
        int hovered = -1, tooltipShownFor = -1, tasksSlot = -1;
        float entered;

        public CatalogRail(CatalogHomeView home, Canvas canvas) { this.home = home; this.canvas = canvas; }

        public void Build()
        {
            var style = home.Style;
            entries.Clear();
            entries.AddRange(DefaultEntries);
            itemRects = new RectTransform[entries.Count];
            effects = new ButtonHoverAlphaEffect[entries.Count];
            stripes = new Image[entries.Count];
            currentCenters = new float[entries.Count];
            entryVisible = new bool[entries.Count];
            tasksSlot = entries.FindIndex(e => e.Route == "tasks");

            rail = (RectTransform)UnityEngine.Object.Instantiate(style.railTemplate, canvas.transform, false).transform;
            rail.sizeDelta = new Vector2(style.railWidth, style.railHeight);
            // Keep the original canvas, collider, backing, round button and icon dimensions.
            // Custom heights beyond the authored canvas need a matching hit surface.
            var canvasRect = (RectTransform)canvas.transform;
            var size = Vector2.Max(canvasRect.sizeDelta, Vector2.Scale(rail.sizeDelta, rail.localScale));
            canvasRect.sizeDelta = size;
            var collider = canvas.transform.parent.GetComponentInChildren<BoxCollider>(true);
            if (collider) collider.size = new Vector3(size.x, size.y, collider.size.z);
            var stock = (RectTransform)rail.GetChild(0);
            var atlas = Resources.Load<Texture2D>("CatalogNavigation");
            for (int i = 0; i < entries.Count; i++)
            {
                int index = i;
                var entry = entries[i];
                var rect = i == entries.Count - 1 ? stock : UnityEngine.Object.Instantiate(stock, rail, false);
                itemRects[i] = rect;
                currentCenters[i] = CenterForSlot(i, entries.Count);
                entryVisible[i] = true;
                rect.anchoredPosition = new Vector2(0, -currentCenters[i]);
                var b = rect.GetComponentInChildren<Button>(true);
                b.name = entry.Name;
                effects[i] = b.GetComponent<ButtonHoverAlphaEffect>();
                b.onClick.AddListener(() => { ClearHover(); home.Navigate(entry.Route); });
                var stripe = Rect(rect, "Selected");
                Box(stripe, -4, 13, 2, 18);
                stripes[i] = Surface(stripe, style.accent, false);
                var icon = b.transform.Find("icon").GetComponent<Image>();
                icon.enabled = false;
                if (entry.Route == "douyin")
                    BuildDouyinGlyph(b, icon, effects[i]);
                else if (entry.Route == AvmFolderBrowser.Tab)
                    FolderGlyph(icon.transform, 22f, Color.white);
                else
                {
                    var graphic = Rect(icon.transform, "Source").gameObject.AddComponent<RawImage>();
                    Stretch(graphic.rectTransform);
                    graphic.texture = atlas;
                    graphic.uvRect = new UnityEngine.Rect(entry.AtlasSlot / 5f, 0, .2f, 1);
                    graphic.color = Color.white;
                    graphic.raycastTarget = false;
                }
                b.gameObject.AddComponent<CatalogHover>().Change = over =>
                {
                    if (over) { hovered = index; entered = Time.unscaledTime; }
                    else if (hovered == index) ClearHover();
                };
            }
            if (tasksSlot >= 0)
            {
                badge = Rect(rail, "Active task count");
                Box(badge, style.railWidth * .5f + 9, currentCenters[tasksSlot] - 24, 20, 16);
                Surface(badge, new Color(1, 1, 1, .92f), false, style.labelSprite);
                count = Text(badge, "Number", "", 10, Color.white, true);
                Stretch(count.rectTransform);
            }
            tipRoot = Rect(rail, "Tooltip");
            Surface(tipRoot, style.surface, false);
            tip = Text(tipRoot, "Name", "", 13, Color.white, true);
            Stretch(tip.rectTransform);
            tipRoot.gameObject.SetActive(false);
        }

        static Texture2D douyinGlyphTexture;

        static void BuildDouyinGlyph(Button button, Image icon, ButtonHoverAlphaEffect effect)
        {
            // Reuse the stock 44x44 rail button styling, hover/selection alpha and 22x22 icon box.
            var graphic = Rect(icon.transform, "Source").gameObject.AddComponent<RawImage>();
            Stretch(graphic.rectTransform);
            graphic.texture = GetOrCreateDouyinGlyphTexture();
            graphic.color = Color.white;
            graphic.raycastTarget = false;
        }

        static Texture2D GetOrCreateDouyinGlyphTexture()
        {
            if (douyinGlyphTexture) return douyinGlyphTexture;
            const int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "DouyinRailGlyph",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave
            };
            var pixels = new Color32[size * size];
            const float aa = 2.4f / size;
            // Centered monochrome music-note silhouette matching the stroke weight of CatalogNavigation icons.
            const float strokeHalf = 0.115f;
            const float stemX = 0.14f;
            const float stemBottomY = -0.34f;
            const float stemTopY = 0.72f;
            const float loopCx = -0.17f;
            const float loopCy = -0.34f;
            const float loopR = 0.31f;
            const float flagCx = 0.64f;
            const float flagCy = 0.72f;
            const float flagR = 0.50f;

            for (int py = 0; py < size; py++)
            {
                float y = ((py + 0.5f) / size) * 2f - 1f;
                for (int px = 0; px < size; px++)
                {
                    float x = ((px + 0.5f) / size) * 2f - 1f;
                    // 1. Vertical stem capsule from (stemX, stemBottomY) to (stemX, stemTopY).
                    float sy = Mathf.Clamp(y, stemBottomY, stemTopY);
                    float dStem = Vector2.Distance(new Vector2(x, y), new Vector2(stemX, sy)) - strokeHalf;

                    // 2. Bottom open note loop: arc from 0 deg (right, tangent to stem) clockwise through
                    // bottom (-90 deg) and left (180 deg) up to 112 deg (upper-left opening).
                    float lx = x - loopCx;
                    float ly = y - loopCy;
                    float lAng = Mathf.Atan2(ly, lx); // [-pi, pi]
                    float dLoop;
                    const float openEnd = 1.95f; // ~112 deg
                    if (lAng <= 0.05f || lAng >= openEnd)
                    {
                        dLoop = Mathf.Abs(Mathf.Sqrt(lx * lx + ly * ly) - loopR) - strokeHalf;
                    }
                    else
                    {
                        float p1x = loopCx + loopR * Mathf.Cos(openEnd);
                        float p1y = loopCy + loopR * Mathf.Sin(openEnd);
                        float d1 = Vector2.Distance(new Vector2(x, y), new Vector2(p1x, p1y)) - strokeHalf;
                        float p2x = loopCx + loopR;
                        float p2y = loopCy;
                        float d2 = Vector2.Distance(new Vector2(x, y), new Vector2(p2x, p2y)) - strokeHalf;
                        dLoop = Mathf.Min(d1, d2);
                    }

                    // 3. Upper-right TikTok/Douyin flag arc: quarter circle centered at (flagCx, flagCy),
                    // sweeping from -180 deg (left, tangent to stem top) to -92 deg (bottom-right tip).
                    float fx = x - flagCx;
                    float fy = y - flagCy;
                    float fAng = Mathf.Atan2(fy, fx);
                    float dFlag;
                    const float flagStart = -Mathf.PI;
                    const float flagEnd = -1.60f; // ~-92 deg
                    if (fAng >= flagStart && fAng <= flagEnd)
                    {
                        dFlag = Mathf.Abs(Mathf.Sqrt(fx * fx + fy * fy) - flagR) - strokeHalf;
                    }
                    else
                    {
                        float e1x = flagCx - flagR;
                        float e1y = flagCy;
                        float d1 = Vector2.Distance(new Vector2(x, y), new Vector2(e1x, e1y)) - strokeHalf;
                        float e2x = flagCx + flagR * Mathf.Cos(flagEnd);
                        float e2y = flagCy + flagR * Mathf.Sin(flagEnd);
                        float d2 = Vector2.Distance(new Vector2(x, y), new Vector2(e2x, e2y)) - strokeHalf;
                        dFlag = Mathf.Min(d1, d2);
                    }

                    float d = Mathf.Min(dStem, Mathf.Min(dLoop, dFlag));
                    float alpha = Mathf.Clamp01(0.5f - d / aa);
                    byte a = (byte)Mathf.RoundToInt(alpha * 255f);
                    pixels[py * size + px] = new Color32(255, 255, 255, a);
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            douyinGlyphTexture = tex;
            return tex;
        }

        float CenterForSlot(int visibleIndex, int visibleCount)
        {
            if (visibleCount <= 1) return home.Style.railHeight * 0.5f;
            if (visibleCount == entries.Count)
            {
                return 28f + visibleIndex * (home.Style.railHeight - 56f) / (visibleCount - 1);
            }
            float pad = visibleCount == 2 ? 56f : 36f;
            float span = Mathf.Max(1f, home.Style.railHeight - pad * 2f);
            return pad + visibleIndex * (span / Mathf.Max(1, visibleCount - 1));
        }

        public void ClearHover()
        {
            hovered = -1;
            tooltipShownFor = -1;
            if (tipRoot && tipRoot.gameObject.activeSelf) tipRoot.gameObject.SetActive(false);
        }

        public void Tick()
        {
            if (hovered < 0 || hovered >= entries.Count) return;
            if (!entryVisible[hovered]) { ClearHover(); return; }
            if (hovered == tooltipShownFor) return;
            if (Time.unscaledTime - entered < home.Style.tooltipSeconds) return;
            tooltipShownFor = hovered;
            Box(tipRoot, home.Style.railWidth + 3, currentCenters[hovered] - 13, 84, 26);
            tip.text = entries[hovered].Name;
            tipRoot.gameObject.SetActive(true);
        }

        public void Refresh()
        {
            if (entries.Count == 0 || itemRects == null) return;
            var caps = home.Repository?.Capabilities;
            bool showPcFolders = caps != null && caps.CanBrowsePcFolders;
            bool showAvmLibrary = caps != null && caps.CanShowAvmLibrary;
            bool showTasks = caps != null && caps.IsSpatialConfigured;

            int visibleCount = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                string route = entries[i].Route;
                bool vis = route == "local" ? showAvmLibrary
                    : route == AvmFolderBrowser.Tab ? showPcFolders
                    : route == "tasks" ? showTasks : true;
                entryVisible[i] = vis;
                if (vis) visibleCount++;
            }

            var type = PlayerApp.GetViewModel()?.CurrentView.Value?.ViewType;
            string selected = type == ViewModel.PlayerViewType.Settings
                ? "settings" : home.InTasks ? "tasks" : home.Source;

            int vIdx = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                bool vis = entryVisible[i];
                if (itemRects[i])
                {
                    if (itemRects[i].gameObject.activeSelf != vis)
                        itemRects[i].gameObject.SetActive(vis);
                    if (vis)
                    {
                        float center = CenterForSlot(vIdx++, visibleCount);
                        currentCenters[i] = center;
                        var position = new Vector2(0, -center);
                        if (itemRects[i].anchoredPosition != position) itemRects[i].anchoredPosition = position;
                    }
                }
                bool on = vis && selected == entries[i].Route;
                if (effects[i] && effects[i].isSelected != on) effects[i].SetSelected(on);
                if (stripes[i]) stripes[i].enabled = on;
            }

            if (hovered >= 0 && (hovered >= entryVisible.Length || !entryVisible[hovered]))
                ClearHover();

            if (badge && count)
            {
                int jobs = showTasks && home.Repository != null ? home.Repository.ActiveCount : 0;
                badge.gameObject.SetActive(showTasks && jobs > 0);
                if (showTasks && tasksSlot >= 0)
                    Box(badge, home.Style.railWidth * .5f + 9, currentCenters[tasksSlot] - 24, 20, 16);
                count.text = jobs > 99 ? "99+" : jobs.ToString();
            }
        }
    }
}
