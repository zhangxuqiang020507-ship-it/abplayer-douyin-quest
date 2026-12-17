using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    [UnityEngine.ExecuteAlways]
    public class AutoRawImageCropper : UnityEngine.MonoBehaviour, IMeshModifier
    {

            [System.NonSerialized] private UnityEngine.UI.RawImage _rawImage;
            [System.NonSerialized] private UnityEngine.Texture _lastTexture;
            [System.NonSerialized] private UnityEngine.Vector2 _lastRectSize;

            private void OnEnable()
            {
                if (_rawImage == null) _rawImage = GetComponent<UnityEngine.UI.RawImage>();
                EnsureCanvasChannels();
                _lastTexture = null;
                _lastRectSize = UnityEngine.Vector2.zero;
                UpdateCrop();
                if (_rawImage != null) _rawImage.SetVerticesDirty();
            }

            private void OnDisable()
            {
                if (_rawImage != null) _rawImage.SetVerticesDirty();
            }

            private void LateUpdate()
            {
                UpdateCrop();
            }

            private void EnsureCanvasChannels()
            {
                if (_rawImage == null) return;
                const AdditionalCanvasShaderChannels needed =
                    AdditionalCanvasShaderChannels.TexCoord1 | AdditionalCanvasShaderChannels.TexCoord2;
                var canvas = _rawImage.canvas;
                if (canvas != null && (canvas.additionalShaderChannels & needed) != needed)
                    canvas.additionalShaderChannels |= needed;
                var root = canvas != null ? canvas.rootCanvas : null;
                if (root != null && root != canvas && (root.additionalShaderChannels & needed) != needed)
                    root.additionalShaderChannels |= needed;
            }

            public void ModifyMesh(Mesh mesh) { }

            public void ModifyMesh(VertexHelper vh)
            {
                if (!enabled || vh == null) return;
                if (_rawImage == null) _rawImage = GetComponent<UnityEngine.UI.RawImage>();
                if (_rawImage == null) return;
                Rect r = _rawImage.rectTransform.rect;
                if (r.width <= 1f || r.height <= 1f) return;
                float halfW = r.width * 0.5f;
                float halfH = r.height * 0.5f;
                float invW = 1f / r.width;
                float invH = 1f / r.height;
                UIVertex v = default;
                int count = vh.currentVertCount;
                for (int i = 0; i < count; i++)
                {
                    vh.PopulateUIVertex(ref v, i);
                    float u = Mathf.Clamp01((v.position.x - r.xMin) * invW);
                    float w = Mathf.Clamp01((v.position.y - r.yMin) * invH);
                    v.uv1 = new Vector2(u, w);
                    v.uv2 = new Vector2(halfW, halfH);
                    vh.SetUIVertex(v, i);
                }
            }

            public void UpdateCrop()
            {
                if (!enabled) return;
                if (_rawImage == null) _rawImage = GetComponent<UnityEngine.UI.RawImage>();
                if (_rawImage == null) return;
                EnsureCanvasChannels();
                if (_rawImage.texture == null) return;

                Rect r = _rawImage.rectTransform.rect;
                if (r.width <= 0f || r.height <= 0f) return;

                if (_rawImage.texture == _lastTexture &&
                    Mathf.Approximately(r.width, _lastRectSize.x) &&
                    Mathf.Approximately(r.height, _lastRectSize.y))
                    return;

                float texW = _rawImage.texture.width;
                float texH = _rawImage.texture.height;
                if (texW <= 0f || texH <= 0f) return;

                _lastTexture = _rawImage.texture;
                _lastRectSize = r.size;

                float targetAspect = r.width / r.height;
                float texAspect = texW / texH;
                if (Mathf.Approximately(targetAspect, texAspect))
                {
                    _rawImage.uvRect = new Rect(0f, 0f, 1f, 1f);
                }
                else if (texAspect > targetAspect)
                {
                    float w = targetAspect / texAspect;
                    _rawImage.uvRect = new Rect((1f - w) * 0.5f, 0f, w, 1f);
                }
                else
                {
                    float h = texAspect / targetAspect;
                    _rawImage.uvRect = new Rect(0f, (1f - h) * 0.5f, 1f, h);
                }
            }
    }
}
