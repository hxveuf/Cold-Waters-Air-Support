using UnityEngine;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 热焰弹的视觉表现：一个明亮的发光小球，从飞机位置向后下方抛出、减速下坠、逐渐缩小并在寿命结束后销毁。
    /// 真正的诱骗判定在 AirSupportSamPatches.TryDecoyMissiles 里做，这里只负责看得见。
    /// </summary>
    internal class AirSupportFlare : MonoBehaviour
    {
        private Vector3 velocity;
        private float life;
        private float age;
        private float startScale;
        private float drag;
        private Transform visual;
        private Material mat;

        internal void Init(Vector3 vel, float lifetime, float size, Color color, float dragPerSec)
        {
            velocity = vel;
            life = Mathf.Max(0.1f, lifetime);
            startScale = size;
            drag = Mathf.Clamp(dragPerSec, 0f, 0.95f);

            GameObject v = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            v.name = "FlareVisual";
            Collider c = v.GetComponent<Collider>();
            if (c != null)
            {
                UnityEngine.Object.Destroy(c);
            }
            visual = v.transform;
            visual.SetParent(transform, false);
            visual.localPosition = Vector3.zero;
            visual.localScale = Vector3.one * startScale;

            Renderer r = v.GetComponent<Renderer>();
            if (r != null)
            {
                Shader sh = Shader.Find("Sprites/Default");
                if (sh == null)
                {
                    sh = Shader.Find("Unlit/Color");
                }
                if (sh == null)
                {
                    sh = Shader.Find("Standard");
                }
                if (sh != null)
                {
                    mat = new Material(sh);
                    mat.color = color;
                    r.material = mat;
                }
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f)
            {
                return;
            }
            age += dt;
            if (age >= life)
            {
                Destroy(gameObject);
                return;
            }
            // 下坠 + 空气阻力
            velocity += Vector3.down * (1.6f * dt);
            velocity *= Mathf.Clamp01(1f - drag * dt);
            transform.position = transform.position + velocity * dt;

            float k = 1f - age / life;
            if (visual != null)
            {
                float s = startScale * Mathf.Lerp(0.15f, 1f, k);
                visual.localScale = new Vector3(s, s, s);
            }
            if (mat != null)
            {
                Color col = mat.color;
                col.a = Mathf.Clamp01(k * 1.4f);
                mat.color = col;
            }
        }

        private void OnDestroy()
        {
            if (mat != null)
            {
                Destroy(mat);
                mat = null;
            }
        }
    }
}
