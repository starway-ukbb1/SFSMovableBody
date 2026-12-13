using System;
using System.Collections.Generic;
using HarmonyLib;
using SFS.World;
using SFS.World.Drag;
using SFS.WorldBase;
using UnityEngine;

namespace SFSMovableBody
{
    /// <summary>
    /// 天体再入激波（轻量版）：让目标小行星进入行星大气层时，
    /// 用游戏原生的 AeroFormula 计算激波强度/温度，并用原生 AeroMesh 在
    /// 天体位置绘制再入激波特效。
    ///
    /// 不改动天体物理（不改质量/轨道），只做视觉；与推力推动 mod 相互独立。
    /// </summary>
    public class AsteroidShockwave : MonoBehaviour
    {
        // 是否为某个星球开启激波特效（codeName）
        public static string TargetCodeName = "Phobos";
        public static bool Enabled = true;
        // 调试：把激波画在玩家火箭附近（而非天体真实位置），用于验证是否纯位置问题
        public static bool ForceCenterAtPlayer = false;

        // 目标天体（进入世界后解析）
        static Planet targetPlanet;

        // 克隆来的 4 个 AeroMesh（激波渲染）
        AeroMesh reentryEdge, reentryOuter, shockEdge, shockOuter;
        GameObject meshRoot;

        // 模板：从玩家火箭 aero 组件复制材质配置（一次性）
        static Aero_Rocket aeroTemplate;

        void Update()
        {
            // 原生火箭代理已接管激波渲染时，轻量版本不再重复绘制
            if (AsteroidRocketProxy.Active != null) { SetVisible(false); return; }
            if (!Enabled) { SetVisible(false); return; }

            // 解析目标星球（懒加载，换世界后重取）
            if (targetPlanet == null || targetPlanet.orbit == null)
            {
                targetPlanet = FindPlanet(TargetCodeName);
                if (targetPlanet == null) { SetVisible(false); return; }
                Debug.Log($"[AsteroidShockwave] 锁定目标 {TargetCodeName}");
            }

            // 找火箭 aero 模板（拿到配置好的 AeroMesh 组件结构）
            if (aeroTemplate == null)
            {
                var rocket = PlayerController.main != null ? PlayerController.main.player.Value as Rocket : null;
                if (rocket != null && rocket.aero != null) aeroTemplate = rocket.aero;
            }

            double t = WorldTime.main != null ? WorldTime.main.worldTime : 0.0;
            Location loc = targetPlanet.GetLocation(t);

            bool inAtmosphere = loc.planet.IsInsideAtmosphere(loc.position);
            bool inside = AeroModule.IsInsideAtmosphereAndIsMoving(loc);

            // 面板读数：任何时刻都显示，便于观察天体离大气多远
            Main.shockInfo = $"{TargetCodeName}: 高度={loc.Height:F0}m 速度={loc.velocity.magnitude:F0}m/s\n" +
                             $"大气内={(inAtmosphere ? "是" : "否")} 触发={(inside ? "是" : "否")}  模板={(aeroTemplate != null ? "有" : "无")}";

            // 只在大气体内且速度 >1 时算激波（游戏原生判据）
            if (!inside) { SetVisible(false); return; }

            float Q, shockOpacity, temperature;
            AeroModule.GetTemperatureAndShockwave(loc, out Q, out shockOpacity, out temperature);
            Main.shockInfo += $"\n激波={shockOpacity:F3} 温度={temperature:F0}";

            // 视觉特效需要 AeroMesh 模板；若拿不到则仅数值
            if (aeroTemplate == null) { SetVisible(false); return; }
            EnsureMeshes();
            DrawShockwave(loc, shockOpacity, temperature);
        }

        void EnsureMeshes()
        {
            if (meshRoot != null) return;
            // 克隆火箭 aero 的 4 个 AeroMesh 所在 GameObject，保留其材质/网格配置
            meshRoot = new GameObject("AsteroidShockwaveMeshes");
            reentryEdge = CloneAeroMesh(aeroTemplate.reentryEdge, meshRoot.transform);
            reentryOuter = CloneAeroMesh(aeroTemplate.reentryOuter, meshRoot.transform);
            shockEdge = CloneAeroMesh(aeroTemplate.shockEdge, meshRoot.transform);
            shockOuter = CloneAeroMesh(aeroTemplate.shockOuter, meshRoot.transform);
            Debug.Log("[AsteroidShockwave] AeroMesh 克隆完成");
        }

        static AeroMesh CloneAeroMesh(AeroMesh src, Transform parent)
        {
            if (src == null) return null;
            GameObject go = UnityEngine.Object.Instantiate(src.gameObject);
            go.transform.SetParent(parent, false);      // 不保留世界位置
            go.transform.localPosition = Vector3.zero;  // 顶点已是世界局部坐标，mesh 对象必须在原点
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            go.name = src.name + "_Asteroid";
            // 模板平时是 inactive（AeroModule 只在再入时 SetActive），
            // 克隆体若 inactive 则 Start() 不执行、mesh 不初始化，且根本不渲染。
            // 强制激活，让 Start() 跑起来拿到新的 Mesh。
            go.SetActive(true);
            var m = go.GetComponent<AeroMesh>();
            if (m != null)
            {
                m.enabled = true;
                if (m.meshFilter == null)
                {
                    m.meshFilter = go.AddComponent<MeshFilter>();
                }
                if (m.meshRenderer == null)
                {
                    m.meshRenderer = go.AddComponent<MeshRenderer>();
                    m.meshRenderer.sortingLayerName = "Default";
                    m.meshRenderer.sortingOrder = 10;
                }
                m.meshRenderer.enabled = true;
                // Start() 会 meshFilter.mesh = new Mesh()；若还没跑或有共享引用，独立一份
                if (m.meshFilter.mesh == null)
                    m.meshFilter.mesh = new Mesh();
                else
                    m.meshFilter.mesh = UnityEngine.Object.Instantiate(m.meshFilter.mesh);
                Debug.Log($"[AsteroidShockwave] 克隆 {go.name}: mesh={(m.meshFilter.mesh != null)} renderer={m.meshRenderer.enabled} mat={(m.meshRenderer.sharedMaterial != null ? m.meshRenderer.sharedMaterial.name : "null")}");
            }
            return m;
        }

        void DrawShockwave(Location loc, float shockOpacity, float temperature)
        {
            // 天体中心：`Location.GetSolarSystemPosition` 已含 loc.position + 父天体链，
            // 再经 WorldView 转成画面局部坐标（与火箭 aero 顶点同一坐标系）。
            Vector2 center = (Vector2)WorldView.ToLocalPosition(loc.GetSolarSystemPosition(loc.time));
            if (ForceCenterAtPlayer && PlayerController.main != null && PlayerController.main.player.Value is Rocket pr && pr.rb2d != null)
                center = pr.rb2d.transform.position; // 画到火箭所在处（视图坐标，调试位置问题）

            // 半径：用天体半径（米）作为激波包围外形
            double radius = targetPlanet.Radius;
            // 顶点方向：面向来流（速度反方向）
            float ang = (float)loc.velocity.AngleRadians - Mathf.PI / 2f;
            Matrix2x2 rotate = Matrix2x2.Angle(-ang);

            // 用一圈点近似天体轮廓作为 exposedSurfaces
            var surfaces = MakeCircleSurfaces(center, (float)radius, rotate);

            var aeroData = GameManager.main.aeroData;
            if (aeroData == null) return;

            // 节流诊断日志（约每 2 秒）：确认温度/激波数值与 mesh 状态
            if (Time.frameCount % 120 == 0)
            {
                Vector2 offset = WorldView.main != null ? (Vector2)WorldView.main.positionOffset.Value : Vector2.zero;
                Debug.Log($"[AsteroidShockwave] temp={temperature:F2} shock={shockOpacity:F3} 速度={loc.velocity.magnitude:F0} 高度={loc.Height:F0} " +
                          $"surfaces={surfaces.Count} center={center} offset={offset} reE={(reentryEdge != null ? reentryEdge.gameObject.activeSelf.ToString() : "null")}");
            }

            if (reentryEdge != null && temperature > 0f)
            {
                var data = new AeroMesh.Data
                {
                    velocityAngle_Rad = ang,
                    localToWorld = Matrix2x2.Angle(ang),
                    data = aeroData.reentry_Edge,
                    curveData = aeroData.reentry_Edge.GetCurveData()
                };
                reentryEdge.GenerateMesh(data, surfaces);
                reentryEdge.SetTemperature(AeroModule.GetIntensity(temperature, 1000f) * 0.7f);
                reentryEdge.gameObject.SetActive(true);
            }
            else reentryEdge?.gameObject.SetActive(false);

            if (reentryOuter != null && temperature > 0f)
            {
                var data = new AeroMesh.Data
                {
                    velocityAngle_Rad = ang,
                    localToWorld = Matrix2x2.Angle(ang),
                    data = aeroData.reentry_Outer,
                    curveData = aeroData.reentry_Outer.GetCurveData(surfaces.Count),
                    sampleCurve = aeroData.reentry_Outer.SampleCurve()
                };
                reentryOuter.GenerateMesh(data, surfaces);
                reentryOuter.SetTemperature(AeroModule.GetIntensity(temperature, 1800f) * 0.6f);
                reentryOuter.gameObject.SetActive(true);
            }
            else reentryOuter?.gameObject.SetActive(false);

            // 激波（冷）层
            if (shockEdge != null)
            {
                shockEdge.SetShockOpacity(shockOpacity);
                shockEdge.gameObject.SetActive(shockOpacity > 0.001f);
            }
            if (shockOuter != null)
            {
                shockOuter.SetShockOpacity(shockOpacity);
                shockOuter.gameObject.SetActive(shockOpacity > 0.001f);
            }
        }

        static List<Surface> MakeCircleSurfaces(Vector2 center, float radius, Matrix2x2 rotate)
        {
            var list = new List<Surface>();
            const int N = 32;
            Vector2 prev = Vector2.zero;
            for (int i = 0; i <= N; i++)
            {
                double a = i / (double)N * Math.PI * 2.0;
                // 先算相对圆心的偏移，旋转后再加回圆心（旋转不能作用于圆心本身）
                Vector2 offset = new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * radius;
                offset = rotate * offset;
                Vector2 p = center + offset;
                if (i > 0) AddLine(list, prev, p);
                prev = p;
            }
            return list;
        }

        // AeroMesh 只用 surface.line（几何），owner/valid 可为默认值。
        // 天体轮廓是完整闭合圆，必须保留所有线段（不能像宇航员那样只留朝右的）。
        static void AddLine(List<Surface> list, Vector2 a, Vector2 b)
        {
            list.Add(new Surface(null, default, new Line2(a, b)));
        }

        void SetVisible(bool v)
        {
            if (reentryEdge != null) reentryEdge.gameObject.SetActive(v && temperaturePositive());
            if (reentryOuter != null) reentryOuter.gameObject.SetActive(v && temperaturePositive());
            if (shockEdge != null) shockEdge.gameObject.SetActive(false);
            if (shockOuter != null) shockOuter.gameObject.SetActive(false);
        }

        bool temperaturePositive() => false; // 由 DrawShockwave 控制；隐藏时统一关

        internal static Planet FindPlanet(string codeName)
        {
            var loader = SFS.Base.planetLoader;
            if (loader == null || loader.planets == null) return null;
            Planet p;
            return loader.planets.TryGetValue(codeName, out p) ? p : null;
        }
    }
}
