using System;
using System.Collections.Generic;
using SFS;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.Translations;
using SFS.Variables;
using SFS.World;
using SFS.World.Drag;
using SFS.WorldBase;
using UnityEngine;

namespace SFSMovableBody
{
    /// <summary>
    /// SFS 1.7 原生 AeroModule.FixedUpdate 只画 reentry（加热变色）网格，
    /// shockEdge/shockOuter 声明了却从不渲染（shockOpacity 只用于镜头抖动/音效）。
    /// 这里显式补上激波渲染：用火箭真实轮廓 + 原生 AeroMesh.Data，和 reentry 完全同一套。
    /// </summary>
    public class AsteroidShockRenderer : MonoBehaviour
    {
        public Rocket rocket;
        public string info = "未激活";

        // 激波拖尾长度 = 天体半径 × shockToRadius（按半径反算，换任何天体都自适应）。
        // 原生 outer.size.y=10 是给几十米火箭用的；半径 1000m 的天体取系数 1.0 时缩放≈100 倍，
        // 拖尾≈1000m 即一个半径，介于「30 倍太小 / 222 太大」之间。
        public float bodyRadius = 0f;        // 生成时由 AsteroidPartFactory 填入 planet.Radius（米）
        public float shockToRadius = 1.0f;   // 激波拖尾长度 / 天体半径

        private int tick;
        private bool materialsLogged;

        /// <summary>一次性打印 shock / reentry 四个网格的材质与 shader 属性，用于确定改色方案。</summary>
        private void LogMaterials(AeroMesh edge, AeroMesh outer)
        {
            if (materialsLogged) return;
            materialsLogged = true;
            try
            {
                var re = rocket.aero.reentryEdge;
                var ro = rocket.aero.reentryOuter;
                DumpMesh("shockEdge", edge);
                DumpMesh("shockOuter", outer);
                DumpMesh("reentryEdge", re);
                DumpMesh("reentryOuter", ro);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AsteroidShockRenderer] LogMaterials 失败: " + e.Message);
            }
        }

        private static void DumpMesh(string label, AeroMesh m)
        {
            if (m == null) { Debug.Log($"[AsteroidShockRenderer] 材质[{label}] null"); return; }
            var mr = m.meshRenderer;
            var mat = mr != null ? mr.sharedMaterial : null;
            if (mat == null) { Debug.Log($"[AsteroidShockRenderer] 材质[{label}] material=null"); return; }
            var sh = mat.shader;
            string props = "";
            if (sh != null)
            {
                int n = sh.GetPropertyCount();
                for (int i = 0; i < n; i++)
                    props += sh.GetPropertyName(i) + "(" + sh.GetPropertyType(i) + ") ";
            }
            Debug.Log($"[AsteroidShockRenderer] 材质[{label}] mat={mat.name} shader={(sh != null ? sh.name : "null")} props=[{props}]");
        }

        private void LateUpdate()
        {
            tick++;
            bool log = tick == 1 || tick % 120 == 0;

            if (rocket == null)
            {
                if (log) Debug.Log("[AsteroidShockRenderer] 跳过: rocket=null");
                return;
            }
            if (rocket.aero == null)
            {
                if (log) Debug.Log("[AsteroidShockRenderer] 跳过: rocket.aero=null（火箭没挂气动模块）");
                return;
            }

            AeroMesh edge = rocket.aero.shockEdge;
            AeroMesh outer = rocket.aero.shockOuter;
            if (edge == null || outer == null)
            {
                if (log) Debug.Log($"[AsteroidShockRenderer] 跳过: shockEdge={edge != null} shockOuter={outer != null}");
                return;
            }
            LogMaterials(edge, outer);

            Location loc = rocket.location.Value;
            if (!AeroModule.IsInsideAtmosphereAndIsMoving(loc))
            {
                SetActive(edge, false);
                SetActive(outer, false);
                if (log) Debug.Log($"[AsteroidShockRenderer] 大气外: h={loc.Height:F0}m v={loc.velocity.magnitude:F0}m/s");
                return;
            }

            AeroModule.GetTemperatureAndShockwave(loc, out float Q, out float nativeOpacity, out float temperature);

            // 原生 GetShockOpacity: temperature>=0 时 num3<=0，drag 被 Mathf.Min 压成 0，
            // 所以非 testShock 模式下 nativeOpacity 恒为 0。必须自己按同一公式去掉那一项。
            float opacity = ComputeShockOpacity(loc, Q);
            if (log)
            {
                bool hasOpacityProp = edge.meshRenderer != null && edge.meshRenderer.sharedMaterial != null
                    && edge.meshRenderer.sharedMaterial.HasProperty("_Opacity");
                float dbgDensity = (float)loc.planet.GetAtmosphericDensity(loc.Height);
                Debug.Log($"[AsteroidShockRenderer] 诊断 v={loc.velocity.magnitude:F0} h={loc.Height:F0} " +
                          $"density={dbgDensity:E2} Q={Q:F1} temp={temperature:F1} 原生={nativeOpacity:F3} 自算={opacity:F3} " +
                          $"active={edge.gameObject.activeSelf} mesh={edge.meshFilter?.mesh != null} _Opacity属性={hasOpacityProp}");
            }

            if (opacity <= 0.001f)
            {
                SetActive(edge, false);
                SetActive(outer, false);
                return;
            }

            var aeroData = GameManager.main != null ? GameManager.main.aeroData : null;
            if (aeroData == null)
            {
                if (log) Debug.Log("[AsteroidShockRenderer] 跳过: aeroData=null");
                return;
            }

            // 与 AeroModule.FixedUpdate 完全一致的角度/旋转约定
            float ang = (float)loc.velocity.AngleRadians - Mathf.PI / 2f;
            Matrix2x2 rotate = Matrix2x2.Angle(0f - ang);
            Matrix2x2 localToWorld = Matrix2x2.Angle(ang);

            // 用火箭的真实部件轮廓（原生静态函数），激波自然贴合天体外形
            var surfaces = AeroModule.GetExposedSurfaces_Burst(
                Aero_Rocket.GetDragSurfaces(rocket.partHolder, rotate));
            if (log) Debug.Log($"[AsteroidShockRenderer] 画激波 surfaces={surfaces.Count} opacity={opacity:F3}");

            // 按半径反算缩放：激波拖尾长度 = 天体半径 × shockToRadius。
            // 原生 outer.size.y=10 是给几十米火箭设计的，所以缩放 = 目标拖尾 / 原生 size.y。
            // 半径 1000m、系数 1.0 → 目标 1000m → 缩放 = 1000/10 = 100。
            // 未拿到半径（bodyRadius<=0）时退回 1 倍，保持原生行为。
            float scale = 1f;
            if (bodyRadius > 0f && aeroData.shock_Outer.size.y > 0.001f)
                scale = bodyRadius * shockToRadius / aeroData.shock_Outer.size.y;

            // 放大激波包络：curveData 从 Vector2.zero 到 size，size.y 就是激波离表面的距离。
            // 同时放大 data 的 top_Move/top_Fade，保持包络比例与渐隐一致。
            // GenerateMesh 会向 curveData 插入插值点，必须传拷贝，否则每帧污染原始资源。
            if (log)
                Debug.Log($"[AsteroidShockRenderer] 包络 size: edge={aeroData.shock_Edge.size} outer={aeroData.shock_Outer.size} bodyR={bodyRadius:F0} 系数={shockToRadius:F2} scale={scale:F1} 拖尾≈{aeroData.shock_Outer.size.y * scale:F0}m");
            // 橙红热色：SFS/Shock shader 只有 _Opacity/_MainTex/_Vertical，无法上色（只能白）。
            // SFS/Reentry shader 有 _Temperature/_Hue/_AlphaMultiplier，橙红就是它算的。
            // 所以运行时把激波网格材质换成 reentry 的（两者顶点色格式相同，都是 AeroMesh 生成）。
            Material matEdge = GetReentryMaterial(rocket.aero.reentryEdge);
            Material matOuter = GetReentryMaterial(rocket.aero.reentryOuter);
            float heatEdge = AeroModule.GetIntensity(temperature, 1000f) * 0.7f;
            float heatOuter = AeroModule.GetIntensity(temperature, 1800f) * 0.6f;

            var dataEdge = MakeScaledData(aeroData.shock_Edge, ang, localToWorld, scale);
            DrawMesh(edge, dataEdge, surfaces, opacity, true, heatEdge, matEdge);

            var dataOuter = MakeScaledData(aeroData.shock_Outer, ang, localToWorld, scale);
            DrawMesh(outer, dataOuter, surfaces, opacity, false, heatOuter, matOuter);

            info = $"激波: opacity={opacity:F3} Q={Q:F0} 速度={loc.velocity.magnitude:F0}m/s 高度={loc.Height:F0}m";
        }

        /// <summary>
        /// 复刻 AeroFormula.GetShockOpacity，但去掉会把 drag 压成 0 的高温抑制项
        /// （原生 temperature>=0 时 num3<=0 → drag 恒为 0 → shockOpacity 恒为 0）。
        ///
        /// 密度用原生 density*2000-0.2 不变——它让地球激波在 12km 以上归零，是有意的设计
        /// （地球 density=0.005/curve=10/height=30km，实测 9.4km 原生强度=0.146、12km=0）。
        /// 只对结果做 gamma 提升（pow 0.55）：弱激波可见、保留高度层次、物理边界不变。
        /// </summary>
        private static float ComputeShockOpacity(Location loc, float Q)
        {
            try
            {
                float density = (float)loc.planet.GetAtmosphericDensity(loc.Height);
                float velocity = (float)loc.velocity.magnitude;
                float shockwaveM = loc.planet.data.atmospherePhysics.shockwaveIntensity;
                float drag = Q / 50f;
                drag = Mathf.Min(drag, Mathf.Max(density * 2000f - 0.2f, 0f));
                drag = Mathf.Min(drag, Mathf.Max((velocity - 100f) / 80f, 0f));
                float native = AeroModule.GetIntensity(drag, 3f) * 2f * shockwaveM;
                // gamma 提升：0.146→0.35、0.72→0.84、12km 仍为 0
                return Mathf.Pow(Mathf.Clamp01(native), 0.55f);
            }
            catch
            {
                return 0f;
            }
        }

        /// <summary>
        /// 克隆激波包络并按 scale 放大所有尺寸字段，保持渐变/UV 比例不变、只是整体变大。
        /// 原生 size 是给几十米火箭用的；半径 1000m 的小行星需要放大才看得清。
        /// </summary>
        private static AeroMesh.Data MakeScaledData(StraightMesh src, float ang, Matrix2x2 localToWorld, float scale)
        {
            var sc = new StraightMesh
            {
                size = src.size * scale,
                top_Move = src.top_Move * scale,
                top_Fade = src.top_Fade * scale,
                side_FadeX = src.side_FadeX * scale,
                textureWidth = src.textureWidth * scale,
                extend = src.extend,
                side_FadeM = src.side_FadeM,
                randomizeHorizontalUV = src.randomizeHorizontalUV,
                startTexAfterTopFade = src.startTexAfterTopFade,
                skipSurfaces = src.skipSurfaces,
                reduceIfBelow = src.reduceIfBelow,
                tail_Resolution = src.tail_Resolution
            };
            return new AeroMesh.Data
            {
                velocityAngle_Rad = ang,
                localToWorld = localToWorld,
                data = sc,
                curveData = sc.GetCurveData()
            };
        }

        /// <summary>取 reentry 网格的材质实例（SFS/Reentry shader，支持 _Temperature 上色）。</summary>
        private static Material GetReentryMaterial(AeroMesh reentryMesh)
        {
            if (reentryMesh == null || reentryMesh.meshRenderer == null) return null;
            return reentryMesh.meshRenderer.sharedMaterial;
        }

        private static readonly int PID_Temperature = Shader.PropertyToID("_Temperature");
        private static readonly int PID_AlphaMultiplier = Shader.PropertyToID("_AlphaMultiplier");
        private static readonly int PID_Hue = Shader.PropertyToID("_Hue");

        private static void DrawMesh(AeroMesh mesh, AeroMesh.Data data, List<Surface> surfaces,
            float shockOpacity, bool edge, float heat, Material reentryMat)
        {
            if (mesh == null) return;
            SetActive(mesh, true);
            // shock mesh 从未被原生激活过，Start() 可能没跑：手动补齐初始化
            if (mesh.meshFilter != null && mesh.meshFilter.mesh == null)
                mesh.meshFilter.mesh = new Mesh();
            if (mesh.meshRenderer != null)
            {
                // 换成 Reentry 材质，_Temperature 才会把激波染成橙红
                if (reentryMat != null && mesh.meshRenderer.sharedMaterial != reentryMat)
                    mesh.meshRenderer.sharedMaterial = reentryMat;
                mesh.meshRenderer.enabled = true;
                mesh.meshRenderer.sortingLayerName = "Default";
                // 小行星本体被 ForceVisible 设成 sortingOrder=100，激波必须更高才看得见
                mesh.meshRenderer.sortingOrder = 150;
            }
            mesh.GenerateMesh(data, surfaces);
            // SFS/Reentry shader 用 _Temperature 上色、_AlphaMultiplier 控透明度（不认 _Opacity）
            var block = new MaterialPropertyBlock();
            if (mesh.meshRenderer != null) mesh.meshRenderer.GetPropertyBlock(block);
            block.SetFloat(PID_Temperature, heat);
            block.SetFloat(PID_AlphaMultiplier, edge ? shockOpacity : shockOpacity * 0.6f);
            if (mesh.meshRenderer != null) mesh.meshRenderer.SetPropertyBlock(block);
        }

        private static void SetActive(AeroMesh mesh, bool active)
        {
            if (mesh != null && mesh.gameObject.activeSelf != active)
                mesh.gameObject.SetActive(active);
        }
    }

    /// <summary>
    /// 让 GameObject 固定在世界某个 Location，跟随相机 positionOffset（与 StaticWorldObject 一致）。
    /// </summary>
    public class WorldPinnedObject : MonoBehaviour
    {
        public WorldLocation location;

        private void Start()
        {
            Apply();
        }

        private void LateUpdate()
        {
            Apply();
        }

        private void Apply()
        {
            if (location == null || WorldView.main == null) return;
            transform.position = WorldView.ToLocalPosition(location.position.Value);
        }
    }

    /// <summary>
    /// 纯代码生成“小行星部件包”——不需要 Unity Editor / AssetBundle / pack mod。
    ///
    /// 做法完全对齐游戏自己的部件系统：
    ///   PartsLoader.CreatePlaceholderPart() 证明 Part 可以在运行时用 AddComponent 造出来；
    ///   CustomPolygon.Output() -> PolygonData.SetData() 提供轮廓与 SurfaceData（原生气动/激波读它）；
    ///   PolygonMesh + PolygonMesh.Initialize() 生成可见网格；
    ///   最后注册进 Base.partsLoader.parts / partVariants，即可被 CreatePart/SpawnBlueprint 使用。
    ///
    /// 外观：用 planet.GetTerrainColor() 逐像素烘焙纹理，UV 与 PolygonMesh 的 bounds 线性映射对齐，
    /// 并把行星纹理的 cutout/旋转一起烘进去，所以得到的部件外观与天体一致。
    /// </summary>
    public static class AsteroidPartFactory
    {
        public static string status = "未生成";

        private const int SilhouettePoints = 96;   // 轮廓采样点数
        private const int BakeSize = 512;          // 烘焙纹理边长

        // 上一枚生成的火箭，重复点击时先销毁，避免累积出多个天体
        private static Rocket lastSpawnedRocket;

        /// <summary>生成一个与 planet 外观一致的 Part 原型并注册到 partsLoader。</summary>
        public static Part BuildAndRegister(Planet planet)
        {
            status = "生成中...";
            try
            {
                if (planet == null) throw new Exception("planet 为空");
                if (Base.partsLoader == null) throw new Exception("partsLoader 未就绪（需在飞行/建造场景）");

                string name = "AsteroidBody_" + planet.codeName;
                double radius = planet.Radius;
                if (radius <= 0) throw new Exception("天体半径非法: " + radius);

                // ---------- 1) 烘焙颜色纹理 ----------
                // PolygonMesh 用 UV_Utility.UV(point, bounds) 把顶点映射到纹理 [0,1]^2。
                // 我们让 bounds = [(-R,-R), (R,R)]，则 uv=(x/R+1)/2, 1-(y/R+1)/2。
                // 反过来对每个纹理像素求对应天体表面坐标，调用 GetTerrainColor 取色。
                // UV bounds 必须覆盖“半径 + 最高地形”，否则山顶顶点 UV>1 采样到纹理外透明区
                double maxTerrain = planet.maxTerrainHeight;
                if (!double.IsFinite(maxTerrain) || maxTerrain < 0) maxTerrain = 0;
                float uvRadius = (float)(radius + maxTerrain + 10.0);

                Texture2D colorTex = BakePlanetTexture(planet, BakeSize, uvRadius);
                Texture2D shapeTex = MakeSolidTexture(BakeSize, new Color(1f, 1f, 1f, 1f), "AsteroidShape");
                Texture2D shadowTex = MakeSolidTexture(BakeSize, new Color(1f, 1f, 1f, 1f), "AsteroidShadow");

                var basic = ScriptableObject.CreateInstance<BasicTexture>();
                basic.name = "AsteroidBasic_" + planet.codeName;
                basic.colorTex = new BasicTexture.Layer { texture = colorTex, flipToLight_X = false, flipToLight_Y = false };
                basic.shapeTex = new BasicTexture.Layer { texture = shapeTex, flipToLight_X = false, flipToLight_Y = false };
                basic.shadowTex = new BasicTexture.Layer { texture = shadowTex, flipToLight_X = false, flipToLight_Y = false };

                // ---------- 2) 造 Part ----------
                GameObject go = new GameObject(name);
                Part part = go.AddComponent<Part>();
                part.displayName = new TranslationVariable(Field.Text("小行星 " + planet.codeName)) { plainText = true };
                part.description = new TranslationVariable(Field.Text("代码生成的外观克隆体")) { plainText = true };

                VariablesModule vars = go.AddComponent<VariablesModule>();
                OrientationModule orient = go.AddComponent<OrientationModule>();
                part.variablesModule = vars;
                part.orientation = orient;
                part.centerOfMass = new Composed_Vector2(Vector2.zero);

                // 质量：与天体真实质量一致（kg）。注意 Composed_Float 构造函数禁止 "E"，
                // 所以用普通十进制字符串（不用科学计数法）。float 最大 ~3.4e38，天体质量没问题。
                double massKg = planet.mass / Main.G;
                string massText = massKg.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
                if (massText.Length > 300) massText = "1e30"; // 兜底，实际不会走到
                part.mass = new Composed_Float(massText);

                // ---------- 3) 轮廓：按角度采样地形高度 ----------
                List<Vector2> verts = new List<Vector2>(SilhouettePoints);
                double[] angles = new double[SilhouettePoints];
                for (int i = 0; i < SilhouettePoints; i++) angles[i] = (double)i / SilhouettePoints * Math.PI * 2.0;
                double[] heights = planet.GetTerrainHeightAtAngles(angles, clampToWater: false);
                for (int i = 0; i < SilhouettePoints; i++)
                {
                    double r = radius + heights[i];
                    Double2 p = Double2.CosSin(angles[i], r);
                    verts.Add(new Vector2((float)p.x, (float)p.y));
                }

                CustomPolygon cp = go.AddComponent<CustomPolygon>();
                cp.polygonVertices = verts;

                PolygonMesh pm = go.AddComponent<PolygonMesh>();
                pm.polygonModule = cp;
                pm.texture = basic;
                // bounds 顺序必须是 左上->左下->右下->右上，UV_Utility.UV 才会正常映射；
                // 其它顺序会退化成 InverseLerp(R,R,...) 除零 -> UV=NaN -> 采样到圆外透明 -> 没材质。
                pm.bounds = new[]
                {
                    new Vector2(-uvRadius,  uvRadius),  // 左上
                    new Vector2(-uvRadius, -uvRadius),  // 左下
                    new Vector2( uvRadius, -uvRadius),  // 右下
                    new Vector2( uvRadius,  uvRadius)   // 右上
                };
                pm.UV_Mode = PolygonMesh.UVOptions.Four_Points;
                pm.type = PolygonMesh.ColorType.Local;
                pm.colorBasic = Color.white;

                ModelSetup2D ms = go.AddComponent<ModelSetup2D>();

                // ---------- 4) 初始化模块（顺序与游戏一致） ----------
                ms.GetRenderers();
                part.InitializePart();
                part.SetSortingLayer("Default");
                pm.GenerateMesh();
                ms.GetRenderers();
                ms.SetMesh();

                // ---------- 5) 隐藏原型并注册进 partsLoader ----------
                // 原型只是模板，必须移出场景渲染，否则它会像另一个天体一样画在原点 → "出现两个"。
                go.SetActive(false);
                Base.partsLoader.parts.TryAdd(name, part);

                // VariantRef：即使不进建造菜单，也注册以便 CreatePart(VariantRef) 能找到
                try
                {
                    var variant = new Variants.Variant();
                    part.variants = new[] { new Variants { variants = new[] { variant } } };
                    var vr = new VariantRef(part, 0, 0);
                    Base.partsLoader.partVariants[vr.GetNameID()] = vr;
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[AsteroidPartFactory] VariantRef 注册失败（不影响 SpawnBlueprint）: " + e.Message);
                }

                status = $"已生成: {name}\n半径={radius:E2} m  顶点={verts.Count}  质量={massKg:E2} kg\n纹理={BakeSize}x{BakeSize}";
                Debug.Log("[AsteroidPartFactory] " + status.Replace("\n", " | "));
                return part;
            }
            catch (Exception e)
            {
                status = "生成失败: " + e.Message;
                Debug.LogException(e);
                return null;
            }
        }

        /// <summary>
        /// 用生成的部件组装一枚【真正的火箭】：反射调用 RocketManager.CreateRocket，
        /// 让游戏自己接上 Rigidbody2D / Physics / WorldLoader / Aero_Rocket。
        /// 于是重力下落、泡水、地形碰撞、再入激波全部走原生链路，不再是跟着相机的贴片。
        /// </summary>
        public static void SpawnTestRocket(Planet planet)
        {
            try
            {
                // 先销毁上一枚生成的火箭，避免重复点击累积出多个
                if (lastSpawnedRocket != null)
                {
                    UnityEngine.Object.Destroy(lastSpawnedRocket.gameObject);
                    lastSpawnedRocket = null;
                    Debug.Log("[AsteroidPartFactory] 已销毁上一枚生成的火箭");
                }

                Part proto = BuildAndRegister(planet);
                if (proto == null) return;

                // 找一个“地球”作为锚点：优先 Earth，其次 spaceCenter 所在行星，最后视角中心
                Planet earth = FindPlanet("Earth");
                if (earth == null && Base.planetLoader != null && Base.planetLoader.spaceCenter != null)
                    earth = Base.planetLoader.spaceCenter.address.GetPlanet();
                if (earth == null && WorldView.main != null) earth = WorldView.main.ViewLocation.planet;
                if (earth == null) throw new Exception("找不到地球锚点");

                // 出生点：地球发射台正上方 50km，看它自由下落砸向地面（地爆天星）
                Double2 anchor = Base.planetLoader.spaceCenter.LaunchPadLocation.position;
                if (anchor.magnitude < 1) anchor = Double2.CosSin(0.0, earth.Radius);
                Double2 outward = anchor.normalized;
                double spawnAltitude = 50000.0;
                Double2 spawnPos = anchor + outward * spawnAltitude;
                // 初速度 500 m/s，径向向下（朝行星中心），让"地爆天星"砸得更猛。
                // 想换方向改 initialVelocity 即可：切向用 new Double2(-outward.y, outward.x) * 500。
                Double2 initialVelocity = -outward * 500.0;
                Location spawnLoc = new Location(earth, spawnPos, initialVelocity);

                // 反射调用 private static RocketManager.CreateRocket(...)
                var createRocket = typeof(RocketManager).GetMethod("CreateRocket",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (createRocket == null) throw new Exception("找不到 RocketManager.CreateRocket");

                // 用一个 PartSave 让游戏原生 CreatePart 生成实例（含 InitializePart）
                var save = new PartSave
                {
                    name = proto.name,
                    position = Vector2.zero,
                    orientation = new Orientation(1f, 1f, 0f)
                };
                Part created = PartsLoader.CreatePart(save, null, null, OnPartNotOwned.Allow, out var ownership);
                if (created == null) throw new Exception("CreatePart 返回 null，ownership=" + ownership);
                created.gameObject.SetActive(true); // 原型已隐藏，克隆体必须显式激活
                ForceVisible(created);

                var joints = new System.Collections.Generic.List<PartJoint>();
                var parts = new System.Collections.Generic.List<Part> { created };

                // ---- 挂一个原生控制部件，让火箭可驾驶（hasControl） ----
                Part controlPart = FindAndClonePart(
                    p => p.HasModule<ControlModule>() && p.HasModule<EngineModule>(),
                    "控制+引擎", parts);
                if (controlPart == null)
                    controlPart = FindAndClonePart(p => p.HasModule<ControlModule>(), "控制", parts);

                // ---- 若控制件没带引擎，再单独挂一个原生引擎部件 ----
                Part enginePart = null;
                if (controlPart == null || !controlPart.HasModule<EngineModule>())
                {
                    enginePart = FindAndClonePart(p => p.HasModule<EngineModule>(), "引擎", parts);
                }

                // 控制件/引擎藏在天体内部（位置=0，被大圆盘包住，不破坏外观）
                // 用 PartJoint 连到天体部件上，交给原生 JointGroup 处理
                if (controlPart != null)
                    joints.Add(new PartJoint(created, controlPart, Vector2.zero));
                if (enginePart != null)
                    joints.Add(new PartJoint(created, enginePart, Vector2.zero));

                var group = new JointGroup(joints, parts);

                Func<Rocket, Location> locFunc = r => spawnLoc;
                object[] args = { group, "AsteroidBody_" + planet.codeName, false, 0f, false, 0f, 0f, locFunc, true };
                Rocket rocket = (Rocket)createRocket.Invoke(null, args);
                if (rocket == null) throw new Exception("CreateRocket 返回 null");
                rocket.stats.Load(-1);
                lastSpawnedRocket = rocket;

                // 挂激波渲染器（原生不画激波，这里补上）
                var shockRenderer = rocket.gameObject.AddComponent<AsteroidShockRenderer>();
                shockRenderer.rocket = rocket;
                shockRenderer.bodyRadius = (float)planet.Radius;   // 激波拖尾按天体半径反算

                // 保留控制与引擎，但默认引擎关闭：先自由下落看“地爆天星”，
                // 需要时玩家自己在游戏里点火（避免持续推力 + 与补丁互博造成卡顿）
                rocket.hasControl.Value = true;
                foreach (EngineModule em in rocket.partHolder.GetModules<EngineModule>())
                    em.engineOn.Value = false;
                rocket.throttle.throttleOn.Value = false;
                rocket.throttle.throttlePercent.Value = 0f;

                // 切到这枚火箭，方便观察它自由下落/泡水
                if (PlayerController.main != null)
                    PlayerController.main.SmoothChangePlayer(rocket);

                status += $"\n真实火箭已生成: alt={spawnAltitude:F0}m 初速=500m/s(径向向下) 已切换视角\n" +
                          $"刚体simulated={rocket.rb2d.simulated} 物理模式={rocket.physics.PhysicsMode}\n" +
                          $"控制件={(controlPart != null ? controlPart.name : "无")} 引擎件={(enginePart != null ? enginePart.name : (controlPart != null ? controlPart.name : "无"))}\n" +
                          $"可驾驶: hasControl={rocket.hasControl.Value} 引擎数={rocket.partHolder.GetModules<EngineModule>().Length}\n" +
                          $"激波渲染器已挂: {shockRenderer != null}";
                Debug.Log("[AsteroidPartFactory] " + status.Replace("\n", " | "));
            }
            catch (Exception e)
            {
                status = "生成真实火箭失败: " + e.Message;
                Debug.LogException(e);
            }
        }

        /// <summary>从游戏自带部件目录里找一个符合条件的部件，克隆出实例并加入 parts 列表。</summary>
        private static Part FindAndClonePart(Func<Part, bool> predicate, string label, List<Part> parts)
        {
            try
            {
                if (Base.partsLoader == null || Base.partsLoader.parts == null) return null;
                foreach (var kv in Base.partsLoader.parts)
                {
                    Part prefab = kv.Value;
                    if (prefab == null || !predicate(prefab)) continue;
                    Part clone = PartsLoader.CreatePart(new VariantRef(prefab, -1, -1), updateAdaptation: false);
                    if (clone == null) continue;
                    clone.gameObject.SetActive(true);
                    clone.name = kv.Key;
                    parts.Add(clone);
                    Debug.Log($"[AsteroidPartFactory] 追加{label}部件: {kv.Key}");
                    return clone;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AsteroidPartFactory] 找{label}部件失败: {e.Message}");
            }
            return null;
        }

        private static Planet FindPlanet(string codeName)
        {
            if (Base.planetLoader == null || Base.planetLoader.planets == null) return null;
            Planet p;
            return Base.planetLoader.planets.TryGetValue(codeName, out p) ? p : null;
        }

        private static void ForceVisible(Part part)
        {
            foreach (MeshRenderer mr in part.GetComponentsInChildren<MeshRenderer>(true))
            {
                mr.enabled = true;
                mr.sortingLayerName = "Default";
                mr.sortingOrder = 100;
            }
            foreach (MeshFilter mf in part.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh == null) mf.sharedMesh = new Mesh();
            }
        }

        private static Texture2D BakePlanetTexture(Planet planet, int size, float uvRadius)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.name = "AsteroidBake_" + planet.codeName;
            tex.wrapMode = TextureWrapMode.Clamp;
            var pixels = new Color[size * size];
            double cutout = planet.data.terrain.TERRAIN_TEXTURE_DATA.planetTextureCutout;
            float rot = -planet.data.terrain.TERRAIN_TEXTURE_DATA.planetTextureRotation;
            double cos = Math.Cos(rot * Math.PI / 180f);
            double sin = Math.Sin(rot * Math.PI / 180f);
            for (int y = 0; y < size; y++)
            {
                // 纹理覆盖 [-uvRadius, uvRadius]；nx,ny 是归一化到该范围的坐标。
                // 顶点（半径 R+地形高度）的 UV 落在纹理内，不会被 clamp 到透明区。
                double ny = ((1.0 - (y + 0.5) / size) * 2.0 - 1.0);
                for (int x = 0; x < size; x++)
                {
                    double nx = ((x + 0.5) / size) * 2.0 - 1.0;
                    // 换算回天体表面方向（相对天体中心），与 Planet.GetTerrainColor 一致
                    double worldX = nx * uvRadius;
                    double worldY = ny * uvRadius;
                    double dirX = worldX / uvRadius; // = nx
                    double dirY = worldY / uvRadius; // = ny
                    // 旋转到行星纹理坐标系，并应用 cutout 缩放
                    double rx = dirX * cos - dirY * sin;
                    double ry = dirX * sin + dirY * cos;
                    Double2 uv = new Double2(rx * cutout * 0.5 + 0.5, ry * cutout * 0.5 + 0.5);
                    Color c;
                    try { c = planet.planetTexture.GetPixelBilinear((float)uv.x, (float)uv.y); }
                    catch { c = Color.gray; }
                    // 全程不透明：轮廓由多边形裁剪，纹理四角根本不会被画出来
                    c.a = 1f;
                    pixels[y * size + x] = c;
                }
            }
            tex.SetPixels(pixels);
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeSolidTexture(int size, Color color, string name)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.name = name;
            tex.wrapMode = TextureWrapMode.Clamp;
            var pixels = new Color[size * size];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = color;
            tex.SetPixels(pixels);
            tex.Apply(false, false);
            return tex;
        }
    }
}
