using UnityEngine.UI;
using System;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;

namespace ABPlayer
{
    public abstract class LoopScrollRectBase : UIBehaviour
    {
        public enum MovementType
        {
            Unrestricted = 0,
            Elastic = 1,
            Clamped = 2,
        }

        public enum ScrollbarVisibility
        {
            Permanent = 0,
            AutoHide = 1,
            AutoHideAndExpandViewport = 2,
        }

        [Serializable]
        public class ScrollRectEvent : UnityEvent<Vector2> { }

        public int totalCount;
        public bool reverseDirection;
        public RectTransform m_Content;
        public bool m_Horizontal = true;
        public bool m_Vertical = true;
        public MovementType m_MovementType = MovementType.Elastic;
        public float m_Elasticity = 0.1f;
        public bool m_Inertia = true;
        public float m_DecelerationRate = 0.135f;
        public float m_ScrollSensitivity = 1.0f;
        public RectTransform m_Viewport;
        public Scrollbar m_HorizontalScrollbar;
        public Scrollbar m_VerticalScrollbar;
        public ScrollbarVisibility m_HorizontalScrollbarVisibility;
        public ScrollbarVisibility m_VerticalScrollbarVisibility;
        public float m_HorizontalScrollbarSpacing;
        public float m_VerticalScrollbarSpacing;
        public ScrollRectEvent m_OnValueChanged = new ScrollRectEvent();

        public RectTransform content { get => m_Content; set => m_Content = value; }
        public RectTransform viewport { get => m_Viewport; set => m_Viewport = value; }

        [NonSerialized] public LoopScrollPrefabSource prefabSource;
        [NonSerialized] public LoopScrollDataSource dataSource;
        [NonSerialized] public Action onScrollPastEnd;

        protected int itemTypeStart;
        protected int itemTypeEnd;
        protected Vector2 m_Velocity;
        protected bool m_Dragging;
        protected Vector2 m_PrevDragLocalPos;

        public Vector2 velocity
        {
            get => m_Velocity;
            set => m_Velocity = value;
        }

        public RectTransform viewRect
        {
            get
            {
                if (m_Viewport != null) return m_Viewport;
                return transform as RectTransform;
            }
        }

        public float verticalNormalizedPosition
        {
            get
            {
                if (m_Content == null || viewRect == null) return 1f;
                float contentHeight = m_Content.rect.height;
                float viewHeight = viewRect.rect.height;
                if (contentHeight <= viewHeight) return 1f;
                float maxScroll = contentHeight - viewHeight;
                return 1f - Mathf.Clamp01(m_Content.anchoredPosition.y / maxScroll);
            }
            set
            {
                if (m_Content == null || viewRect == null) return;
                float contentHeight = m_Content.rect.height;
                float viewHeight = viewRect.rect.height;
                float maxScroll = Mathf.Max(0f, contentHeight - viewHeight);
                Vector2 pos = m_Content.anchoredPosition;
                pos.y = (1f - Mathf.Clamp01(value)) * maxScroll;
                m_Content.anchoredPosition = pos;
                m_OnValueChanged?.Invoke(new Vector2(0f, Mathf.Clamp01(value)));
            }
        }

        public virtual void ClearCells()
        {
            if (m_Content == null) return;
            for (int i = m_Content.childCount - 1; i >= 0; i--)
            {
                Transform child = m_Content.GetChild(i);
                if (prefabSource != null)
                {
                    prefabSource.ReturnObject(child);
                }
                else
                {
                    if (Application.isPlaying)
                        UnityEngine.Object.Destroy(child.gameObject);
                    else
                        UnityEngine.Object.DestroyImmediate(child.gameObject);
                }
            }
            itemTypeStart = 0;
            itemTypeEnd = 0;
        }

        public virtual void RefreshCells()
        {
            if (!Application.isPlaying || m_Content == null || dataSource == null) return;
            int childCount = m_Content.childCount;
            for (int i = 0; i < childCount; i++)
            {
                int dataIdx = itemTypeStart + i;
                if (dataIdx >= 0 && (totalCount < 0 || dataIdx < totalCount))
                {
                    dataSource.ProvideData(m_Content.GetChild(i), dataIdx);
                }
            }
        }

        public virtual void RefreshItemCount()
        {
            if (!m_Content || prefabSource == null) return;
            while (itemTypeEnd > totalCount && m_Content.childCount > 0)
            {
                prefabSource.ReturnObject(m_Content.GetChild(m_Content.childCount - 1));
                itemTypeEnd--;
            }
            while (itemTypeEnd < totalCount) BindCell(itemTypeEnd++, false);
            RefreshCells();
            LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
        }

        public virtual void RefillCells(int startItem = 0, bool fillViewRect = false, float contentOffset = 0f)
        {
            if (m_Content == null) return;

            ClearCells();

            if (totalCount == 0 || prefabSource == null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
                return;
            }

            int startIdx = Mathf.Max(0, startItem);
            int countToCreate = totalCount > 0 ? totalCount : 0;
            itemTypeStart = startIdx;
            itemTypeEnd = startIdx;

            for (int idx = startIdx; idx < countToCreate; idx++)
            {
                BindCell(idx, false);
                itemTypeEnd = idx + 1;
            }

            Vector2 anchored = m_Content.anchoredPosition;
            anchored.y = contentOffset;
            m_Content.anchoredPosition = anchored;
            m_Velocity = Vector2.zero;

            LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
            Canvas.ForceUpdateCanvases();
        }

        protected void BindCell(int index, bool first)
        {
            var go = prefabSource.GetObject(index);
            if (!go) return;
            var cell = go.transform;
            cell.SetParent(m_Content, false);
            if (first) cell.SetAsFirstSibling();
            cell.localScale = Vector3.one;
            cell.localRotation = Quaternion.identity;
            var position = cell.localPosition;
            cell.localPosition = new Vector3(position.x, position.y, 0);
            go.SetActive(true);
            go.name = $"DiscoveryCell_{index}";
            dataSource?.ProvideData(cell, index);
        }

        public int GetFirstItem(out float offset)
        {
            offset = m_Content != null ? m_Content.anchoredPosition.y : 0f;
            return itemTypeStart;
        }

        public int GetLastItem(out float offset)
        {
            offset = m_Content != null ? m_Content.anchoredPosition.y : 0f;
            return Mathf.Max(itemTypeStart, itemTypeEnd - 1);
        }

        public void ScrollByDelta(Vector2 delta)
        {
            if (m_Content == null) return;
            Vector2 pos = m_Content.anchoredPosition;
            if (m_Horizontal) pos.x += delta.x;
            if (m_Vertical) pos.y += delta.y;
            ClampAndSetContentAnchoredPosition(pos);
        }

        protected void ClampAndSetContentAnchoredPosition(Vector2 pos)
        {
            if (m_Content == null) return;
            RectTransform vp = viewRect;
            bool pastVerticalEnd = false;
            if (vp != null && m_MovementType != MovementType.Unrestricted)
            {
                float maxScrollY = Mathf.Max(0f, m_Content.rect.height - vp.rect.height);
                if (m_Vertical && pos.y > maxScrollY + 0.5f) pastVerticalEnd = true;
                float clampedY = Mathf.Clamp(pos.y, 0f, maxScrollY);
                if (!Mathf.Approximately(clampedY, pos.y)) m_Velocity.y = 0f;
                pos.y = clampedY;
                float maxScrollX = Mathf.Max(0f, m_Content.rect.width - vp.rect.width);
                float clampedX = Mathf.Clamp(pos.x, -maxScrollX, 0f);
                if (!Mathf.Approximately(clampedX, pos.x)) m_Velocity.x = 0f;
                pos.x = clampedX;
            }
            m_Content.anchoredPosition = pos;
            m_OnValueChanged?.Invoke(new Vector2(0f, verticalNormalizedPosition));
            if (pastVerticalEnd) onScrollPastEnd?.Invoke();
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            m_Dragging = false;
            m_Velocity = Vector2.zero;
        }

        protected virtual void LateUpdate()
        {
            if (!Application.isPlaying || m_Content == null) return;
            if (!m_Dragging && m_Inertia && m_Velocity.sqrMagnitude > 0.01f)
            {
                float dt = Time.unscaledDeltaTime;
                Vector2 pos = m_Content.anchoredPosition + m_Velocity * dt;
                m_Velocity *= Mathf.Pow(m_DecelerationRate, dt);
                ClampAndSetContentAnchoredPosition(pos);
            }
        }
    }

    public interface LoopScrollPrefabSource
    {
        GameObject GetObject(int index);
        void ReturnObject(Transform trans);
    }

    public interface LoopScrollDataSource
    {
        void ProvideData(Transform transform, int idx);
    }

    public abstract class LoopScrollRect : LoopScrollRectBase,
        IInitializePotentialDragHandler, IBeginDragHandler, IDragHandler, IEndDragHandler, IScrollHandler
    {
        private bool m_FirstDragFrame;

        protected override void OnDisable()
        {
            m_FirstDragFrame = false;
            base.OnDisable();
        }

        public virtual void OnInitializePotentialDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            m_Velocity = Vector2.zero;
        }

        public virtual void OnBeginDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            if (!IsActive() || m_Content == null) return;
            m_Dragging = true;
            m_FirstDragFrame = true;
            m_Velocity = Vector2.zero;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(viewRect, eventData.position, eventData.pressEventCamera, out m_PrevDragLocalPos);
        }

        public virtual void OnDrag(PointerEventData eventData)
        {
            if (!m_Dragging || eventData.button != PointerEventData.InputButton.Left) return;
            if (!IsActive() || m_Content == null) return;
            if (RectTransformUtility.ScreenPointToLocalPointInRectangle(viewRect, eventData.position, eventData.pressEventCamera, out Vector2 localCursor))
            {
                Vector2 delta = localCursor - m_PrevDragLocalPos;
                if (delta.sqrMagnitude < 1e-6f) return;
                m_PrevDragLocalPos = localCursor;
                Vector2 newPos = m_Content.anchoredPosition;
                if (m_Horizontal) newPos.x += delta.x;
                if (m_Vertical) newPos.y += delta.y;
                float dt = Mathf.Max(0.001f, Time.unscaledDeltaTime);
                if (m_FirstDragFrame)
                {
                    m_FirstDragFrame = false;
                    // Guard initial velocity seed against coalesced threshold-crossing spikes while preserving flicks.
                    Vector2 instantVel = delta / dt;
                    const float maxSeedSpeed = 3600f;
                    if (instantVel.sqrMagnitude > maxSeedSpeed * maxSeedSpeed)
                        instantVel = instantVel.normalized * maxSeedSpeed;
                    m_Velocity = instantVel * 0.5f;
                }
                else
                {
                    m_Velocity = Vector2.Lerp(m_Velocity, delta / dt, 0.5f);
                }
                ClampAndSetContentAnchoredPosition(newPos);
            }
        }

        public virtual void OnEndDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            m_Dragging = false;
            m_FirstDragFrame = false;
        }

        public virtual void OnScroll(PointerEventData data)
        {
            if (!IsActive() || m_Content == null) return;
            // On Quest/Android, ScrollViewJoystickController owns smooth linear thumbstick scrolling.
            if (Application.platform == RuntimePlatform.Android) return;
            Vector2 delta = data.scrollDelta;
            delta.y *= -1f;
            float scaledY = Mathf.Clamp(delta.y * m_ScrollSensitivity, -400f, 400f);
            ScrollByDelta(new Vector2(0f, scaledY));
        }
    }

    public class LoopVerticalScrollRect : LoopScrollRect
    {
        protected override void Awake()
        {
            base.Awake();
            m_Horizontal = false;
            m_Vertical = true;
        }
    }
}
