using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed class CatalogDetailDrawer : MonoBehaviour
    {
        CatalogHomeView home;
        CatalogAppearance Style => home.Style;
        Canvas main;
        Transform drawerRoot;
        RectTransform front, shade, sheet, similarList, lightbox;
        Button persistentClose, retryConnection;
        CanvasGroup frontAlpha;
        ScrollRect similarScroll, tagScroll;
        readonly List<(RectTransform card, RawImage thumb, string url)> similarCovers = new();
        float similarStride;
        TMP_Text coverStatusBadgeText;
        readonly Tween openFade = new();
        readonly List<Coroutine> subRoutines = new();
        Coroutine loadRoutine;
        CatalogMedia current, pending;
        JObject detail, similar, previews;
        int version, picture;
        bool changingFavorite;
        string[] shots = Array.Empty<string>();
        string lastLiveSignature = "", lastStructSignature = "";

        public bool IsOpen => current != null;
        public RectTransform Front => front;

        public static bool HasRichDetail(JObject json)
        {
            if (json == null) return false;
            static bool HasText(JToken t) => !string.IsNullOrWhiteSpace((string)t);
            static bool HasArray(JToken t) => t is JArray arr && arr.Count > 0;
            if (HasText(json["display_code"]) || HasText(json["code"]) || HasText(json["year"]) ||
                HasText(json["studio"]) || HasText(json["series"]) || HasText(json["plot"]) ||
                HasText(json["overview"]) || HasText(json["summary"]) || HasText(json["director"]))
                return true;
            if (HasArray(json["actresses"]) || HasArray(json["genres"]) || HasArray(json["tags"]) ||
                HasArray(json["collections"]))
                return true;
            if (CatalogMedia.Flag(json["subtitle"]) || CatalogMedia.Flag(json["uncensored"]) ||
                CatalogMedia.Flag(json["leak"]) || CatalogMedia.Flag(json["hd4k"]) ||
                CatalogMedia.Flag(json["vr"]))
                return true;
            int validFiles = (json["files"] as JArray ?? new JArray()).OfType<JObject>()
                .Count(f => !CatalogMedia.Flag(f["missing"]) && (((int?)f["id"] ?? (int?)f["file_id"] ?? 0) > 0));
            return validFiles > 1;
        }

        public void Initialize(CatalogHomeView owner, Canvas canvas)
        {
            home = owner;
            main = canvas;

            shade = Rect(home.MainRoot, "Detail backdrop");
            Stretch(shade);
            Surface(shade, new Color(0f, 0f, 0f, .52f), false, null);
            shade.gameObject.SetActive(false);

            // Match ABPlayer.unity's working SearchPanel/TopBar/SettingsPanel 3-node raycast architecture:
            //   Local details root (scale 1, layer 0): PointableCanvas + RayInteractable
            //     ├─ Collider (scale 1, layer 0): BoxCollider + ColliderSurface + PlaneSurface (never touched by overlay layer)
            //     └─ Local details (scale 0.001): Canvas + CanvasScaler + GraphicRaycaster + PlayerOverlayCanvas (Underlay -5, captureLayer 9)
            var uiParent = canvas.transform.parent.parent;
            var rootGo = new GameObject("Local details root");
            rootGo.layer = 0;
            drawerRoot = rootGo.transform;
            drawerRoot.SetParent(uiParent, false);
            drawerRoot.localScale = Vector3.one;
            rootGo.SetActive(false);

            var colliderGo = new GameObject("Collider");
            colliderGo.layer = 0;
            colliderGo.transform.SetParent(drawerRoot, false);
            colliderGo.transform.localScale = Vector3.one;
            var box = colliderGo.AddComponent<BoxCollider>();
            box.size = new Vector3(Style.drawerSize.x * .001f, Style.drawerSize.y * .001f, .00001f);
            box.center = Vector3.zero;
            var colliderSurface = colliderGo.AddComponent<ColliderSurface>();
            colliderSurface.InjectAllColliderSurface(box);
            var selectPlane = colliderGo.AddComponent<PlaneSurface>();
            selectPlane.Facing = PlaneSurface.NormalFacing.Backward;
            selectPlane.DoubleSided = true;

            front = Rect(drawerRoot, "Local details");
            front.gameObject.layer = 0;
            front.sizeDelta = Style.drawerSize;
            front.localScale = Vector3.one * .001f;
            front.localPosition = Vector3.zero;
            front.localRotation = Quaternion.identity;

            var fc = front.gameObject.AddComponent<Canvas>();
            fc.renderMode = RenderMode.WorldSpace;
            fc.worldCamera = null;
            fc.sortingOrder = canvas.sortingOrder + 20;
            front.gameObject.AddComponent<CanvasScaler>();
            front.gameObject.AddComponent<GraphicRaycaster>();
            frontAlpha = front.gameObject.AddComponent<CanvasGroup>();

            var pointable = rootGo.AddComponent<PointableCanvas>();
            pointable.InjectAllPointableCanvas(fc);
            var ray = rootGo.AddComponent<RayInteractable>();
            ray.InjectAllRayInteractable(colliderSurface);
            ray.InjectOptionalSelectSurface(selectPlane);
            ray.InjectOptionalPointableElement(pointable);

            // Use Underlay depth -5 (between UIParent at -2 and CursorUnderlayRenderer at -10)
            // and isolated captureLayer 9 so the controller ray & cursor render cleanly ON TOP of the popup
            // and UIParent's layer-7 capture camera never bleeds into the drawer.
            var overlay = front.gameObject.AddComponent<PlayerOverlayCanvas>();
            overlay._overlayEnabled = true;
            overlay.releaseOnDisable = true;
            overlay.maxTextureSize = 2048;
            overlay.renderInterval = 1;
            overlay.layer = 5;
            overlay.captureLayerOverride = OverlayCaptureLayers.DetailDrawer;
            overlay.SetFixedTextureBounds(Style.drawerSize);
            overlay.SetComposition(OVROverlay.OverlayType.Underlay, -5);

            var original = uiParent.Find("SharedBackgroundPanel").GetComponent<PassthroughFrostedPanel>();
            var baseImage = original.GetComponentInChildren<Image>(true);
            var face = Rect(front, "Panel background");
            Stretch(face);
            Surface(face, baseImage.color, true, Style.panelSprite);
            var glass = front.gameObject.AddComponent<PassthroughFrostedPanel>();
            glass.frostedMaterialTemplate = original.frostedMaterialTemplate;
            glass.gaussianBlurMaterialTemplate = original.gaussianBlurMaterialTemplate;
            glass.windowHistoryMaterialTemplate = original.windowHistoryMaterialTemplate;
            glass.gaussianBlurSigmaPixels = original.gaussianBlurSigmaPixels;

            sheet = Rect(front, "Details body");
            Stretch(sheet);

            persistentClose = PillButton(front, "× 关闭", Close, Style, false, false, 18f);
            persistentClose.name = "关闭";
            Box((RectTransform)persistentClose.transform, Style.drawerSize.x - 28f - 104f, 22f, 104f, 46f);
            retryConnection = PillButton(front,"AVM 片匣已离线 · 重试", home.RetryOfflineService, Style, true, false, 18f);
            retryConnection.name = "Retry drawer connection";
            Box((RectTransform)retryConnection.transform, Style.drawerSize.x * .5f - 160f, Style.drawerSize.y - 68f, 320f, 46f);
            retryConnection.gameObject.SetActive(false);
        }

        internal void UpdateServiceHint(ServiceCapabilitySnapshot caps)
        {
            if (!retryConnection) return;
            bool offline = IsOpen && caps.AvmStatus == ServiceAvailability.Offline;
            retryConnection.gameObject.SetActive(offline);
            if (offline && !lightbox) retryConnection.transform.SetAsLastSibling();
        }

        void StopLoadCoroutines()
        {
            if (loadRoutine != null) { StopCoroutine(loadRoutine); loadRoutine = null; }
            for (int i = 0; i < subRoutines.Count; i++)
                if (subRoutines[i] != null) StopCoroutine(subRoutines[i]);
            subRoutines.Clear();
        }

        public void Open(CatalogMedia media)
        {
            if (media == null || media.MovieId <= 0) return;
            StopLoadCoroutines();
            version++;
            pending = media;
            // Keep the previous drawer interactive until the next detail actually arrives.
            changingFavorite = false;
            loadRoutine = StartCoroutine(Load(media, version));
        }

        void PresentDrawer()
        {
            bool wasActive = drawerRoot.gameObject.activeSelf;
            shade.gameObject.SetActive(true);
            shade.SetAsLastSibling();
            home.BlockGrid(true);
            drawerRoot.position = main.transform.position - main.transform.forward * Style.drawerDepthMetres;
            drawerRoot.rotation = main.transform.rotation;
            front.localPosition = Vector3.zero;
            front.localRotation = Quaternion.identity;
            front.localScale = Vector3.one * .001f;
            drawerRoot.gameObject.SetActive(true);
            if (!wasActive && frontAlpha)
            {
                frontAlpha.alpha = 0f;
                openFade.PlaySmooth(this, 0.14f, t => { if (frontAlpha) frontAlpha.alpha = t; });
            }
            else if (frontAlpha)
            {
                openFade.Stop(this);
                frontAlpha.alpha = 1f;
            }
        }

        IEnumerator Load(CatalogMedia media, int generation)
        {
            string path = "/api/movies/" + media.MovieId;
            bool gotDetail = false;
            long detailCode = 0;
            JObject fetched = null;
            subRoutines.Add(StartCoroutine(home.Repository.Avm.Get(path, (json, code) =>
            {
                if (generation != version) return;
                fetched = json;
                detailCode = code;
                gotDetail = true;
            })));

            while (generation == version && !gotDetail) yield return null;
            if (generation != version) yield break;
            pending = null;

            if (fetched == null)
            {
                home.Feedback(CatalogTransport.Error(detailCode));
                UpdateServiceHint(home.Repository.Capabilities);
                yield break;
            }
            if (!HasRichDetail(fetched))
            {
                Close();
                if (detailCode == 401 || detailCode == 403)
                {
                    home.Feedback(CatalogTransport.Error(detailCode));
                    yield break;
                }
                home.Play(media);
                yield break;
            }

            if (lightbox) { lightbox.gameObject.SetActive(false); Destroy(lightbox.gameObject); lightbox = null; }
            similarScroll = tagScroll = null;
            similarList = null;
            similar = previews = null;
            shots = Array.Empty<string>();
            current = media;
            detail = fetched;
            current.LibraryId = (string)detail?["library_id"] ?? current.LibraryId;
            if (detail["favorite"] != null)
                home.Repository.SyncLocalFavorite(current, CatalogMedia.Flag(detail["favorite"]));
            PresentDrawer();
            Build();
            UpdateServiceHint(home.Repository.Capabilities);

            bool gotPreviews = false, gotSimilar = false;
            subRoutines.Add(StartCoroutine(home.Repository.Avm.Get(path + "/previews", (json, _) =>
            {
                if (generation != version) return;
                previews = json;
                gotPreviews = true;
            })));
            subRoutines.Add(StartCoroutine(home.Repository.Avm.Get(path + "/similar?limit=18", (json, _) =>
            {
                if (generation != version) return;
                similar = json;
                gotSimilar = true;
            })));

            while (generation == version && (!gotPreviews || !gotSimilar)) yield return null;
            if (generation != version) yield break;
            UpdateShots();
            PopulateSimilar();
        }

        (int partId, int partIndex, SpatialCacheItem cache) ResolvePrimaryPart((int id, long size, string label)[] validParts, JObject progressObj)
        {
            if (validParts.Length > 1)
            {
                int resumeFileId = (int?)detail?["file_id"] ?? (int?)progressObj?["file_id"] ?? 0;
                int primaryIndex = resumeFileId > 0 ? Array.FindIndex(validParts, p => p.id == resumeFileId) : -1;
                if (primaryIndex < 0) primaryIndex = 0;
                int primaryId = validParts[primaryIndex].id;
                var partCache = home.Repository.FindForPart(current, primaryId, primaryIndex, validParts.Length);
                return (primaryId, primaryIndex, partCache);
            }
            int singleId = validParts.Length == 1 ? validParts[0].id : -1;
            return (singleId, 0, home.Repository.FindForPart(current, singleId));
        }

        string ComputeStructuralSignature(out int pct)
        {
            pct = -1;
            if (current == null) return "";
            var parts = AvmMultipartResolver.DrawerChoices(detail?["files"] as JArray);
            var primary = ResolvePrimaryPart(parts, detail?["progress"] as JObject);
            var c = primary.cache;
            bool fav = home.Repository.IsFavorite(current);
            pct = c != null ? Mathf.FloorToInt(c.Progress * 20f) : -1;
            string partSig = parts.Length > 1
                ? string.Join(",", parts.Select((p, i) => {
                    var pc = home.Repository.FindForPart(current, p.id, i, parts.Length);
                    return $"{p.id}:{pc?.State}:{pc?.Full}";
                }))
                : "";
            return $"{current.MovieId}|{primary.partId}|{c?.State}|{c?.Retained}|{c?.Full}|{fav}|{partSig}";
        }

        internal void RefreshLiveState()
        {
            if (!IsOpen || detail == null) return;
            string structSig = ComputeStructuralSignature(out int pct);
            string dynSig = $"{structSig}|{pct}";
            if (dynSig == lastLiveSignature) return;
            lastLiveSignature = dynSig;
            // When only the conversion percentage ticked, update the cover badge text in place instead of rebuilding the whole drawer.
            if (structSig == lastStructSignature && coverStatusBadgeText)
            {
                var parts = AvmMultipartResolver.DrawerChoices(detail?["files"] as JArray);
                var primary = ResolvePrimaryPart(parts, detail?["progress"] as JObject);
                var cache = primary.cache;
                if (cache != null && cache.Active && cache.State != "queued")
                {
                    coverStatusBadgeText.text = $"3D {Mathf.Min(99, Mathf.FloorToInt(cache.Progress * 100))}%";
                    return;
                }
            }
            Build();
        }

        public void ScrollBy(float delta)
        {
            if (lightbox) return;
            ScrollRect target = similarScroll;
            bool simCanScroll = similarScroll && similarScroll.content && similarScroll.content.rect.height > similarScroll.viewport.rect.height + 1f;
            bool tagCanScroll = tagScroll && tagScroll.content && tagScroll.content.rect.height > tagScroll.viewport.rect.height + 1f;
            if (tagCanScroll && (!simCanScroll || IsRayOnLeftColumn()))
                target = tagScroll;
            if (!target || !target.content) return;
            float limit = Mathf.Max(0, target.content.rect.height - target.viewport.rect.height);
            target.content.anchoredPosition = new Vector2(0, Mathf.Clamp(target.content.anchoredPosition.y + delta, 0, limit));
            if (target == similarScroll) UpdateSimilarCovers();
        }

        bool IsRayOnLeftColumn()
        {
            if (!front) return false;
            var cd = ABPlayer.Interaction.CommonData.Instance;
            if (!cd) return false;
            RayInteractor[] rays =
            {
                cd.rightControllerRayInteractor,
                cd.leftControllerRayInteractor,
                cd.rightHandRayInteractor,
                cd.leftHandRayInteractor
            };
            RayInteractor fallback = null;
            for (int i = 0; i < rays.Length; i++)
            {
                var ray = rays[i];
                if (!ray || !ray.isActiveAndEnabled || !ray.CollisionInfo.HasValue) continue;
                var hit = ray.Interactable;
                if (hit && drawerRoot && hit.transform.IsChildOf(drawerRoot))
                {
                    Vector3 local = front.InverseTransformPoint(ray.CollisionInfo.Value.Point);
                    return local.x < (-Style.drawerSize.x * 0.5f + 976f);
                }
                if (!fallback) fallback = ray;
            }
            if (!fallback || !fallback.CollisionInfo.HasValue) return false;
            Vector3 fallbackLocal = front.InverseTransformPoint(fallback.CollisionInfo.Value.Point);
            return fallbackLocal.x < (-Style.drawerSize.x * 0.5f + 976f);
        }

        public bool DismissStep()
        {
            if (lightbox && lightbox.gameObject.activeSelf)
            {
                Lightbox(-1);
                return true;
            }
            if (IsOpen || pending != null)
            {
                Close();
                return true;
            }
            return false;
        }

        public void Close()
        {
            openFade.Stop(this);
            bool hadPending = pending != null;
            if (!IsOpen && !hadPending) return;
            StopLoadCoroutines();
            version++;
            pending = null;
            if (!IsOpen) return;
            current = null;
            lastLiveSignature = "";
            lastStructSignature = "";
            coverStatusBadgeText = null;
            tagScroll = null;
            if (lightbox) { lightbox.gameObject.SetActive(false); Destroy(lightbox.gameObject); lightbox = null; }
            if (frontAlpha) frontAlpha.alpha = 1f;
            ReleasePictures();
            drawerRoot.gameObject.SetActive(false);
            shade.gameObject.SetActive(false);
            home.BlockGrid(false);
        }

        void UpdateShots()
        {
            int previousCount = shots.Length;
            var list = new List<string>();
            string coverUrl = home.Repository.Avm.Asset("/api/cover/" + current.MovieId + "?w=960");
            if (!string.IsNullOrEmpty(coverUrl)) list.Add(coverUrl);
            foreach (var u in (previews?["urls"] as JArray ?? new JArray()).Values<string>())
            {
                string full = home.Repository.Avm.Asset(u);
                if (!string.IsNullOrEmpty(full) && !list.Contains(full)) list.Add(full);
            }
            shots = list.ToArray();
            if (lightbox && lightbox.gameObject.activeSelf && shots.Length > previousCount && shots.Length > 0)
                Lightbox(Mathf.Clamp(picture, 0, shots.Length - 1));
        }

        void Build()
        {
            float oldSimScroll = similarScroll && similarScroll.content ? similarScroll.content.anchoredPosition.y : 0f;
            float oldTagScroll = tagScroll && tagScroll.content ? tagScroll.content.anchoredPosition.y : 0f;
            lastStructSignature = ComputeStructuralSignature(out int sigPct);
            lastLiveSignature = $"{lastStructSignature}|{sigPct}";
            UpdateShots();
            ReleasePictures();
            Clear(sheet);
            tagScroll = null;
            coverStatusBadgeText = null;

            float W = Style.drawerSize.x, H = Style.drawerSize.y;
            const float padX = 28f, padY = 26f;
            const float dividerX = 976f;
            const float coverW = 480f, coverH = 324f; // 1.481 (~3:2 full DVD jacket cover)
            float infoX = padX + coverW + 24f;
            float infoW = dividerX - 18f - infoX;

            var fileArray = (detail?["files"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(f => !CatalogMedia.Flag(f["missing"])).ToArray();
            var validParts = AvmMultipartResolver.DrawerChoices(detail?["files"] as JArray);
            bool hasParts = validParts.Length > 1;
            var progressObj = detail?["progress"] as JObject;
            var primary = ResolvePrimaryPart(validParts, progressObj);
            var cache = primary.cache;
            bool has3DCache = cache?.Full == true;
            bool serverHasLock = cache?.HasRetention == true;
            bool retained = serverHasLock && cache.Retained;
            bool stereo = current.Native || has3DCache;
            bool isFav = home.Repository.IsFavorite(current);

            // ---------------- Left Top: Big 3:2 Full Cover ----------------
            string coverSource = home.Repository.Avm.Asset("/api/cover/" + current.MovieId + "?w=960");
            var coverBtn = PictureButton(sheet, "Cover", () => Lightbox(0));
            var coverRect = (RectTransform)coverBtn.transform;
            Box(coverRect, padX, padY, coverW, coverH);

            var frameMat = current.Native ? null : home.DrawerMaterialFor(cache);
            if (frameMat)
            {
                var rimRect = Rect(coverRect, "Optical frame");
                Box(rimRect, -16f, -16f, coverW + 32f, coverH + 32f);
                var rimImg = rimRect.gameObject.AddComponent<Image>();
                rimImg.material = frameMat;
                rimImg.raycastTarget = false;
            }

            var coverImg = Picture(coverRect, "Cover image", coverSource, false, 16f);
            Stretch(coverImg.rectTransform);

            // Cover top-left 3D & retention status badge
            string statusLabel = current.Native ? "原生 3D"
                : cache?.Full == true ? (retained ? "3D ✓ · 已固定" : serverHasLock ? "3D ✓ · 自动回收" : "3D ✓")
                : cache?.Active == true ? (cache.State == "queued" ? "等待 3D" : $"3D {Mathf.Min(99, Mathf.FloorToInt(cache.Progress * 100))}%")
                : cache?.State == "error" ? "3D 失败" : "";
            if (!string.IsNullOrEmpty(statusLabel))
            {
                float bw = Mathf.Clamp(statusLabel.Length * 13f + 26f, 88f, 168f);
                var badgeRect = Rect(coverRect, "Status badge");
                Box(badgeRect, 14f, 14f, bw, 32f);
                Surface(badgeRect, new Color(1f, 1f, 1f, .86f), false, Style.labelSprite);
                var stTxt = Text(badgeRect, "Text", statusLabel, 16f, Color.white, true);
                stTxt.fontStyle = FontStyles.Bold;
                Stretch(stTxt.rectTransform);
                coverStatusBadgeText = stTxt;
            }

            // Cover bottom resume progress strip (unwatched AVM movies return "progress": null as JValue(null),
            // so cast to JObject first to avoid Newtonsoft.Json InvalidOperationException on JValue indexing).
            double resume = (double?)progressObj?["position"]
                ?? (double?)progressObj?["position_seconds"]
                ?? (double?)detail?["resume_position"] ?? 0;
            if (resume > 0)
            {
                float ratio = current.Duration > 0 ? Mathf.Clamp01((float)(resume / current.Duration)) : 0f;
                var strip = Rect(coverRect, "Resume strip");
                Box(strip, 12f, coverH - 48f, coverW - 24f, 36f);
                Surface(strip, new Color(1f, 1f, 1f, .82f), false, Style.labelSprite);
                var rtxt = Text(strip, "Resume time", "上次看到 " + TimeSpan.FromSeconds(resume).ToString(@"h\:mm\:ss"), 15f, Color.white, true);
                Box(rtxt.rectTransform, 10f, 3f, coverW - 44f, 20f);
                if (ratio > 0f)
                {
                    var track = Rect(strip, "Track");
                    Box(track, 14f, 26f, coverW - 52f, 4f);
                    Surface(track, new Color(1f, 1f, 1f, .28f), false, Style.Pill);
                    var fill = Rect(track, "Fill");
                    Box(fill, 0f, 0f, Mathf.Max(6f, (coverW - 52f) * ratio), 4f);
                    Surface(fill, Style.readyFrame, false, Style.Pill);
                }
            }

            // ---------------- Left Top-Right: Eyebrow + Title + Actions + Retention Hint ----------------
            float curY = padY;
            string code = (string)detail?["display_code"] ?? (string)detail?["code"] ?? "";
            float metaX = infoX;
            if (!string.IsNullOrEmpty(code))
            {
                float cw = Mathf.Clamp(code.Length * 13f + 26f, 88f, 180f);
                var codeBg = Rect(sheet, "Code badge");
                Box(codeBg, metaX, curY, cw, 32f);
                Surface(codeBg, new Color(1f, 1f, 1f, .90f), false, Style.Pill);
                var codeTxt = Text(codeBg, "Code", code, 17f, new Color32(22, 24, 30, 255), true);
                codeTxt.fontStyle = FontStyles.Bold;
                Stretch(codeTxt.rectTransform);
                metaX += cw + 12f;
            }

            long totalBytes = fileArray.Sum(f => (long?)f["size"] ?? 0L);
            string metaLine = string.Join(" · ", new[]
            {
                (string)detail?["year"],
                current.Duration > 0 ? Mathf.RoundToInt(current.Duration / 60f) + " 分钟" : null,
                totalBytes > 0 ? FormatBytes(totalBytes) : null
            }.Where(v => !string.IsNullOrEmpty(v)));
            if (!string.IsNullOrEmpty(metaLine))
            {
                var metaTxt = PanelText(sheet, "Metadata", metaLine, 17f, new Color(1f, 1f, 1f, .92f));
                Box(metaTxt.rectTransform, metaX, curY + 2f, dividerX - 18f - metaX, 28f);
            }
            curY += 42f;

            // Title (up to 3 crisp lines)
            var titleTxt = PanelText(sheet, "Movie title", current.Title, 24f, Style.ink);
            titleTxt.font = Style.cardTemplate.Title.font;
            titleTxt.fontStyle = FontStyles.Bold;
            titleTxt.textWrappingMode = TextWrappingModes.Normal;
            Box(titleTxt.rectTransform, infoX, curY, infoW, 96f);
            curY += 106f;

            // Action Pills (Unified ABPlayer PillButton geometry: primary 3D/2D + secondary + favorite)
            const float actH = 44f, actGap = 10f;
            float ax = infoX;
            void AddAction(string name, string caption, float width, Action onClick, bool selected = false)
            {
                var btn = PillButton(sheet, caption, onClick, Style, selected, false, 18.5f);
                btn.name = name;
                if (onClick == null) btn.interactable = false;
                Box((RectTransform)btn.transform, ax, curY, width, actH);
                ax += width + actGap;
            }

            bool canUseRtx = home.Repository.Capabilities.CanUseRtx3D;
            string playMainText = stereo ? "播放 3D" : "立即播放";
            int primaryFileId = primary.partId;
            int primaryIdx = primary.partIndex;
            // Header play actions pass part=-1 so /api/quest/playback/{id} preserves the server's resume part & bookmark;
            // only explicit Part N pills in the bottom strip override feed.requestedPart.
            AddAction(playMainText, playMainText, 146f, () => home.Play(current, false, -1, cache, force3D: stereo), true);
            if (stereo) AddAction("2D 播放", "2D 播放", 116f, () => home.Play(current, true, -1, cache));
            else if (canUseRtx)
            {
                string qLabel = cache?.Active == true ? "已在队列" : "先转 3D";
                AddAction(qLabel, qLabel, 124f, () =>
                {
                    if (validParts.Length > 0)
                        home.Repository.EnqueueForPart(current, primaryFileId, primaryIdx, validParts.Length, home.Feedback);
                    else
                        home.Queue(current);
                });
            }
            else if (home.Repository.Capabilities.IsSpatialOnline)
                AddAction("PC 3D", home.Repository.Capabilities.ConversionError, 192f, null);

            if (detail != null)
            {
                string favLabel = isFav ? "♥ 已收藏" : "♡ 收藏";
                const float favW = 132f;
                if (ax + favW > dividerX - 18f)
                {
                    curY += actH + 12f;
                    ax = infoX;
                }
                AddAction("收藏影片", favLabel, favW, ToggleLocalFavorite, isFav);
            }
            curY += actH + 12f;

            string hint = retained ? "电脑已固定此缓存"
                : has3DCache && serverHasLock ? "满容后自动回收，可在电脑上固定缓存"
                : cache?.Active == true ? "电脑正在转换 3D"
                : !current.Native && isFav ? "已加入 AVM 片匣收藏" : "";
            if (!string.IsNullOrEmpty(hint))
            {
                var hintBg = Rect(sheet, "Retention hint bg");
                Box(hintBg, infoX, curY, infoW, 30f);
                Surface(hintBg, new Color(0f, 0f, 0f, .16f), false, Style.Pill);
                var hintTxt = PanelText(hintBg, "Retention hint", hint, 14.5f, new Color(1f, 1f, 1f, .94f));
                Box(hintTxt.rectTransform, 14f, 0f, infoW - 28f, 30f);
            }

            // ---------------- Left Middle: Full-Width Clickable Tag & Filter Cluster ----------------
            float tagY = padY + coverH + 20f;
            float tagW = dividerX - padX - 18f;
            float tagH = hasParts ? (H - padY - 76f - tagY) : (H - padY - tagY);
            BuildTagCluster(padX, tagY, tagW, tagH, oldTagScroll);

            // ---------------- Left Bottom: Conditional Multi-Part Strip ----------------
            if (hasParts)
            {
                float stripY = H - padY - 64f;
                float stripW = dividerX - padX - 18f;
                var strip = Rect(sheet, "File parts");
                Box(strip, padX, stripY, stripW, 64f);
                RoundedSurface(strip, new Color(0f, 0f, 0f, .16f), 20f, false);

                var lbl = PanelText(strip, "Parts label", "版本/分段", 18f, new Color(1f, 1f, 1f, .92f));
                Box(lbl.rectTransform, 18f, 14f, 88f, 36f);

                var clip = Rect(strip, "Parts viewport");
                Box(clip, 114f, 10f, stripW - 128f, 44f);
                Surface(clip, Color.clear, true);
                clip.gameObject.AddComponent<RectMask2D>();
                var pscroll = clip.gameObject.AddComponent<ScrollRect>();
                pscroll.vertical = false;
                pscroll.viewport = clip;
                pscroll.movementType = ScrollRect.MovementType.Clamped;
                var prow = Rect(clip, "Parts items");
                int resumeFileId = (int?)detail?["file_id"] ?? (int?)progressObj?["file_id"] ?? 0;
                int highlightIndex = resumeFileId > 0 ? Array.FindIndex(validParts, p => p.id == resumeFileId) : -1;
                if (highlightIndex < 0) highlightIndex = 0;
                float px = 0f;
                for (int i = 0; i < validParts.Length; i++)
                {
                    int idx = i;
                    int fileId = validParts[i].id;
                    var partCache = home.Repository.FindForPart(current, fileId, idx, validParts.Length);
                    bool showPart3DTag = !current.Native && partCache?.Full == true;
                    string caption = validParts[i].label;
                    if (validParts[i].size > 0) caption += " · " + FormatBytes(validParts[i].size);
                    if (showPart3DTag) caption += " · 3D";
                    float pw = Mathf.Max(114f, 54f + caption.Length * 10.5f);
                    var pb = PillButton(prow, caption, () => home.Play(current, false, fileId, partCache, force3D: showPart3DTag), Style, idx == highlightIndex, false, 17f);
                    pb.name = "Part " + (idx + 1);
                    Box((RectTransform)pb.transform, px, 2f, pw, 40f);
                    px += pw + 10f;
                }
                Box(prow, 0f, 0f, Mathf.Max(clip.rect.width, px), 44f);
                pscroll.content = prow;
            }

            // ---------------- Vertical Hairline Divider ----------------
            var vline = Rect(sheet, "Column divider");
            Box(vline, dividerX, padY, 2f, H - padY * 2f);
            Surface(vline, new Color(1f, 1f, 1f, .18f), false, null);

            // ---------------- Right Column: 2-Column 3:2 Similar Recommendations + Close ----------------
            float railX = dividerX + 20f;
            float railInnerW = W - railX - padX;
            var simHeading = PanelText(sheet, "Similar heading", "相似推荐", 22f, Style.ink);
            simHeading.font = Style.cardTemplate.Title.font;
            simHeading.fontStyle = FontStyles.Bold;
            Box(simHeading.rectTransform, railX, padY + 4f, railInnerW - 118f, 34f);

            if (persistentClose && !lightbox) persistentClose.transform.SetAsLastSibling();

            var simVp = Rect(sheet, "Similar viewport");
            Box(simVp, railX, padY + 48f, railInnerW, H - padY * 2f - 48f);
            Surface(simVp, Color.clear, true);
            var simMask = simVp.gameObject.AddComponent<RectMask2D>();
            simMask.softness = new Vector2Int(0, 10);
            similarScroll = simVp.gameObject.AddComponent<ScrollRect>();
            similarScroll.horizontal = false;
            similarScroll.viewport = simVp;
            similarScroll.movementType = ScrollRect.MovementType.Clamped;
            similarScroll.scrollSensitivity = 36f;

            similarList = Rect(simVp, "Similar items");
            similarList.anchorMin = new Vector2(0, 1);
            similarList.anchorMax = similarList.pivot = new Vector2(1, 1);
            similarList.sizeDelta = Vector2.zero;
            similarScroll.content = similarList;

            similarScroll.onValueChanged.AddListener(_ => UpdateSimilarCovers());
            PopulateSimilar(oldSimScroll);
        }

        void BuildTagCluster(float x, float y, float maxWidth, float maxHeight, float oldTagScroll = 0f)
        {
            if (detail == null || maxHeight < 44f) return;

            string synopsis = ((string)detail["plot"] ?? (string)detail["overview"] ?? (string)detail["summary"] ?? "").Trim();
            string director = ((string)detail["director"] ?? "").Trim();

            var tagLabel = PanelText(sheet, "Tags hint", "标签与筛选（点击直接筛选 AVM 片匣）", 15.5f, new Color(1f, 1f, 1f, .92f));
            Box(tagLabel.rectTransform, x, y, maxWidth, 24f);

            float vpY = y + 28f, vpH = Mathf.Max(40f, maxHeight - 28f);
            var vp = Rect(sheet, "Tag viewport");
            Box(vp, x, vpY, maxWidth, vpH);
            Surface(vp, Color.clear, true);
            var mask = vp.gameObject.AddComponent<RectMask2D>();
            mask.softness = new Vector2Int(0, 8);
            var scroll = vp.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.viewport = vp;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;
            tagScroll = scroll;

            var content = Rect(vp, "Tag content");
            content.anchorMin = new Vector2(0, 1);
            content.anchorMax = content.pivot = new Vector2(1, 1);
            content.sizeDelta = Vector2.zero;
            scroll.content = content;

            float cx = 0f, cy = 0f;
            const float chipH = 42f, gapX = 10f, gapY = 10f;
            int chipCount = 0;

            void Place(float w)
            {
                if (cx > 0f && cx + w > maxWidth)
                {
                    cx = 0f;
                    cy += chipH + gapY;
                }
            }

            // 1. Clickable attribute flag pills (中字 / 无码 / 流出 / 4K / VR)
            var attrs = new (string flagId, string jsonKey, string label)[]
            {
                ("subtitle", "subtitle", "中字"), ("uncensored", "uncensored", "无码"),
                ("leak", "leak", "流出"), ("hd4k", "hd4k", "4K"), ("vr", "vr", "VR")
            };
            foreach (var a in attrs)
            {
                if (!CatalogMedia.Flag(detail[a.jsonKey])) continue;
                float w = Mathf.Clamp(a.label.Length * 16f + 30f, 64f, 104f);
                Place(w);
                string flagId = a.flagId;
                var btn = PillButton(content, a.label, () => home.SetDetailFilter("flags", flagId), Style, false, false, 16f);
                btn.name = "Attr " + a.label;
                Box((RectTransform)btn.transform, cx, cy, w, chipH);
                cx += w + gapX;
                chipCount++;
            }

            // 2. Clickable actress chips with circular avatar
            var actresses = (detail["actresses"] as JArray ?? new JArray())
                .Select(t => t.Type == JTokenType.Object ? (string)t["name"] : (string)t)
                .Where(s => !string.IsNullOrEmpty(s)).Distinct().ToArray();
            foreach (var name in actresses)
            {
                string value = name;
                float w = Mathf.Clamp(value.Length * 15f + 56f, 108f, 220f);
                Place(w);
                var btn = PillButton(content, "", () => home.SetDetailFilter("actress", value), Style, false, false, 16f);
                btn.name = "Actress " + value;
                var br = (RectTransform)btn.transform;
                Box(br, cx, cy, w, chipH);
                var av = Picture(br, "Avatar", home.Repository.Avm.Asset("/api/avatar/" + CatalogTransport.Q(value)), true);
                Box(av.rectTransform, 7f, 7f, 28f, 28f);
                var lbl = btn.GetComponentInChildren<TMP_Text>(true);
                lbl.text = value;
                lbl.alignment = TextAlignmentOptions.MidlineLeft;
                Box(lbl.rectTransform, 40f, 0f, w - 48f, chipH);
                cx += w + gapX;
                chipCount++;
            }

            // 3. Clickable studio, series, genres, tags (all visible & scrollable, never dropped!)
            void AddTagGroup(string field, IEnumerable<string> items)
            {
                foreach (var raw in items.Where(s => !string.IsNullOrEmpty(s)).Distinct())
                {
                    string f = field, v = raw;
                    float w = Mathf.Clamp(v.Length * 15f + 30f, 76f, 230f);
                    Place(w);
                    var btn = PillButton(content, v, () => home.SetDetailFilter(f, v), Style, false, false, 16f);
                    Box((RectTransform)btn.transform, cx, cy, w, chipH);
                    cx += w + gapX;
                    chipCount++;
                }
            }

            AddTagGroup("studio", new[] { (string)detail["studio"] });
            AddTagGroup("series", new[] { (string)detail["series"] });
            AddTagGroup("genre", (detail["genres"] as JArray ?? new JArray()).Select(t => t.Type == JTokenType.Object ? (string)t["name"] : (string)t));
            AddTagGroup("tag", (detail["tags"] as JArray ?? new JArray()).Select(t => t.Type == JTokenType.Object ? (string)t["name"] : (string)t));

            float nextY = chipCount > 0 ? cy + chipH + 10f : 0f;
            if (!string.IsNullOrEmpty(director) || !string.IsNullOrEmpty(synopsis))
            {
                string bodyText = !string.IsNullOrEmpty(director) && !string.IsNullOrEmpty(synopsis)
                    ? $"导演：{director}\n{synopsis}"
                    : !string.IsNullOrEmpty(director) ? $"导演：{director}" : synopsis;
                var synTxt = PanelText(content, "Synopsis", bodyText, 16f, new Color(1f, 1f, 1f, .86f));
                synTxt.textWrappingMode = TextWrappingModes.Normal;
                synTxt.overflowMode = TextOverflowModes.Overflow;
                synTxt.alignment = TextAlignmentOptions.TopLeft;
                float estH = Mathf.Max(30f, synTxt.GetPreferredValues(bodyText, maxWidth - 8f, 0f).y + 8f);
                Box(synTxt.rectTransform, 0f, nextY, maxWidth - 8f, estH);
                nextY += estH + 8f;
            }

            if (chipCount == 0)
            {
                tagLabel.text = !string.IsNullOrEmpty(director) || !string.IsNullOrEmpty(synopsis) ? "影片简介" : "";
                if (string.IsNullOrEmpty(tagLabel.text)) tagLabel.gameObject.SetActive(false);
            }

            content.sizeDelta = new Vector2(0, Mathf.Max(nextY, 40f));
            if (oldTagScroll > 0f && content.sizeDelta.y > vpH)
                content.anchoredPosition = new Vector2(0f, Mathf.Clamp(oldTagScroll, 0f, content.sizeDelta.y - vpH));
        }

        void ReleasePictures()
        {
            similarCovers.Clear();
            if (home.Network) home.Network.Covers.UnbindTree(sheet);
        }

        void UpdateSimilarCovers()
        {
            if (!IsOpen || !similarScroll || !similarList || similarStride <= 0 || similarCovers.Count == 0) return;
            float top = Mathf.Max(0, similarList.anchoredPosition.y);
            int first = Mathf.FloorToInt(top / similarStride) * 2;
            int end = (Mathf.CeilToInt((top + similarScroll.viewport.rect.height) / similarStride) + 1) * 2;
            for (int i = 0; i < similarCovers.Count; ++i)
            {
                var (card, thumb, url) = similarCovers[i];
                bool wanted = i >= first && i < end;
                if (!card || card.gameObject.activeSelf == wanted) continue;
                card.gameObject.SetActive(wanted);
                if (wanted)
                {
                    if (!thumb.TryGetComponent<RoundedCoverCropper>(out _))
                        thumb.gameObject.AddComponent<RoundedCoverCropper>().Bind(thumb, Style.cardTemplate.Cover.material, 14f);
                    home.Network.BindCover(thumb, url, null);
                }
                else
                {
                    home.Network.Covers.Unbind(thumb);
                    thumb.texture = null;
                }
            }
        }

        void PopulateSimilar(float offset = 0)
        {
            if (!similarList) return;
            home.Network.Covers.UnbindTree(similarList);
            similarCovers.Clear();
            Clear(similarList);
            var items = (similar?["items"] as JArray ?? new JArray()).OfType<JObject>()
                .Select(r => CatalogMedia.Local(r, home.Network.avmOrigin))
                .Where(m => m != null && m.MovieId != current?.MovieId)
                .Take(18).ToList();

            float railW = similarScroll.viewport.rect.width;
            if (railW < 100f) railW = Style.drawerSize.x - 996f - 28f;

            if (items.Count == 0)
            {
                var empty = PanelText(similarList, "Similar empty", similar == null ? "正在加载推荐…" : "暂无相似推荐", 17.5f, new Color(1f, 1f, 1f, .90f), true);
                Box(empty.rectTransform, 0f, 36f, railW, 48f);
                similarList.sizeDelta = new Vector2(0, 120f);
                return;
            }

            // 2-Column Visual 3:2 Recommendations Grid (6 visible immediately, up to 18 scrollable)
            const int cols = 2;
            const float gapX = 14f, gapY = 14f;
            float cardW = (railW - gapX) / cols;
            float thumbH = Mathf.Round(cardW / 1.488f); // exact 3:2 full jacket proportion
            float cardH = thumbH + 62f;
            similarStride = cardH + gapY;

            for (int i = 0; i < items.Count; i++)
            {
                var target = items[i];
                int col = i % cols, row = i / cols;
                float cx = col * (cardW + gapX);
                float cy = row * (cardH + gapY);

                var cardBtn = PictureButton(similarList, "Similar " + target.MovieId, () => Open(target));
                var cardRect = (RectTransform)cardBtn.transform;
                Box(cardRect, cx, cy, cardW, cardH);
                var cardBg = (Image)cardBtn.targetGraphic;
                cardBg.sprite = Style.Pill;
                if (cardBg.sprite && cardBg.sprite.border != Vector4.zero) cardBg.type = Image.Type.Sliced;
                cardBg.color = new Color(0f, 0f, 0f, .16f);
                cardBg.gameObject.AddComponent<PillShape>().Bind(cardBg, 16f);

                var thumb = Rect(cardRect, "Cover").gameObject.AddComponent<RawImage>();
                thumb.raycastTarget = false;
                Box(thumb.rectTransform, 0f, 0f, cardW, thumbH);
                similarCovers.Add((cardRect, thumb, target.Cover));
                cardRect.gameObject.SetActive(false);

                string codeText = !string.IsNullOrEmpty(target.Author) ? target.Author : $"#{target.MovieId}";
                var codeLabel = PanelText(cardRect, "Code", codeText, 14f, Style.muted);
                codeLabel.fontStyle = FontStyles.Bold;
                Box(codeLabel.rectTransform, 10f, thumbH + 5f, cardW - 50f, 20f);

                var nameLabel = PanelText(cardRect, "Title", target.Title, 15.5f, Style.ink);
                nameLabel.font = Style.cardTemplate.Title.font;
                Box(nameLabel.rectTransform, 10f, thumbH + 26f, cardW - 20f, 28f);

                var quickPlay = PillButton(cardRect, "▶", () => home.Play(target), Style, false, false, 16f);
                quickPlay.name = "播放 " + codeText;
                Box((RectTransform)quickPlay.transform, cardW - 54f, 8f, 46f, 38f);
            }

            int totalRows = Mathf.CeilToInt(items.Count / (float)cols);
            similarList.sizeDelta = new Vector2(0, totalRows * (cardH + gapY) + 10f);
            similarList.anchoredPosition = new Vector2(0, Mathf.Clamp(offset, 0,
                Mathf.Max(0, similarList.sizeDelta.y - similarScroll.viewport.rect.height)));
            UpdateSimilarCovers();
        }

        RawImage Picture(Transform parent, string name, string url, bool portrait = false, float cornerRadius = 12f)
        {
            var image = Rect(parent, name).gameObject.AddComponent<RawImage>();
            image.raycastTarget = false;
            if (portrait)
            {
                image.material = Style.cardTemplate.Avatar.material;
                image.gameObject.AddComponent<AutoRawImageCropper>();
            }
            else
            {
                image.gameObject.AddComponent<RoundedCoverCropper>().Bind(image, Style.cardTemplate.Cover.material, cornerRadius, 1.5f);
            }
            home.Network.BindCover(image, url, null);
            return image;
        }

        void ToggleLocalFavorite()
        {
            if (changingFavorite || home.Repository.Busy(current)) return;
            changingFavorite = true;
            int stamp = version;
            home.ToggleFavorite(current, message =>
            {
                if (stamp != version) return;
                changingFavorite = false;
                home.Feedback(message);
                Build();
            });
        }

        void Lightbox(int index)
        {
            if (lightbox) { lightbox.gameObject.SetActive(false); Destroy(lightbox.gameObject); lightbox = null; }
            if (index < 0 || index >= shots.Length) return;
            picture = index;
            lightbox = Rect(front, "剧照灯箱");
            Stretch(lightbox);
            var bgImg = Surface(lightbox, new Color(.04f, .05f, .08f, .96f), true, Style.panelSprite);
            var bg = AttachButton(lightbox, bgImg);
            bg.onClick.AddListener(() => Lightbox(-1));

            float W = Style.drawerSize.x, H = Style.drawerSize.y;
            var photoArea = Rect(lightbox, "Image area");
            Box(photoArea, 44f, 32f, W - 88f, H - 116f);
            var image = Rect(photoArea, "Full image").gameObject.AddComponent<RawImage>();
            image.raycastTarget = false;
            Stretch(image.rectTransform);
            var fitter = image.gameObject.AddComponent<AspectRatioFitter>();
            fitter.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
            home.Network.BindCover(image, shots[index], null);
            if (image.texture && image.texture.height > 0)
                fitter.aspectRatio = (float)image.texture.width / image.texture.height;

            if (shots.Length > 1)
            {
                var prev = PillButton(lightbox, "上一张", () => Lightbox((picture + shots.Length - 1) % shots.Length), Style, false, false, 18f);
                Box((RectTransform)prev.transform, 36f, H - 68f, 132f, 46f);
                var next = PillButton(lightbox, "下一张", () => Lightbox((picture + 1) % shots.Length), Style, false, false, 18f);
                Box((RectTransform)next.transform, 180f, H - 68f, 132f, 46f);
                var count = Text(lightbox, "Counter", $"{picture + 1} / {shots.Length}", 18f, Style.muted, true);
                Box(count.rectTransform, W * .5f - 60f, H - 64f, 120f, 38f);
            }
            var close = PillButton(lightbox, "关闭", () => Lightbox(-1), Style, true, false, 18f);
            Box((RectTransform)close.transform, W - 156f, H - 68f, 120f, 46f);
        }

        static string FormatBytes(long bytes)
        {
            if (bytes >= 1_000_000_000L) return string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", bytes / 1e9);
            return string.Format(CultureInfo.InvariantCulture, "{0:0} MB", bytes / 1e6);
        }

        internal static (int id, long size, string filename)[] SelectPlayablePartEntries(JArray files, int preferredFileId = 0) =>
            AvmMultipartResolver.SelectPlayablePartEntries(files, preferredFileId);
    }
}
