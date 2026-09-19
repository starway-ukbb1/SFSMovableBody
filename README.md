# SFSTriangleOrbit · 三角形混沌轨道

> Spaceflight Simulator 模组 —— 让星球**沿三角形运行**，顺便把"轨道"从一道圆锥曲线变成可编辑的几何。

SFS 的轨道是标准开普勒轨道（圆锥曲线）。本模组在世界装配期捕获目标星球的 `Orbit` 实例，
把它的位置与速度每帧改写，于是那颗星球会沿着你指定的**任意几何**走 —— 三角形、停驻、单向前进、跟着鼠标跑、
甚至把你手画的一条环原样回放。附带三体模式。

> 这不是"换个贴图"的玩具：轨道被改写后**引力环境会跟着变**（天体相对位置变了），
> 所以它同时也是个"制造非现实引力场景"的工具。

---

## 使用

改 `Main.cs` 顶部的静态字段，重编译即可（**没有热键**，运行时通过 `OnGUI` 面板切换模式）：

```csharp
// 让哪些星球走三角形。codeName 区分大小写，可填多个。
public static readonly string[] TargetCodeNames = { "Moon" };

public static double OverrideRadius  = 0;   // 三角形外接圆半径(米)。0 = 用该星球原本的半长轴 sma
public static double OverridePeriod  = 0;   // 三角形绕行周期(秒)。0 = 用该星球原本的轨道周期
public static double PrecessionRate  = 0.0; // 整体缓慢进动角速度(rad/s)，>0 时边转边扭，更"混沌"
public static double RotationOffset  = Math.PI / 2.0;  // 初始朝向（默认让一个顶点朝上）
public static double PixelToMeter    = 2000.0;         // 鼠标/画环模式下 屏幕像素→米（按游戏内缩放调）
```

## 六种模式（`OrbitMode`）

| 模式 | 行为 |
|---|---|
| `Triangle` | 沿三角形匀速绕行（默认） |
| `Stop` | 就地停驻（冻结在自然位置，速度清零） |
| `Forward` | 沿当前速度方向单向前进，不回落 |
| `MouseFollow` | 跟随鼠标（用 `PixelToMeter` 换算） |
| `DrawLoop` | 你在屏幕上画一条环，天体按采样点**原样回放** |
| `ThreeBody` | 三体式相互作用 |

`PrecessionRate > 0` 会让整个三角形缓慢旋转，所以每圈路径都不重合 —— 这就是名字里"混沌"的来源。

---

## 原理

- 静态构造里应用 Harmony 补丁，在 `Planet.SetupInteractions`（世界装配期）捕获目标 `Orbit` 实例，
  存进 `Dictionary<Orbit, TParams>`。
- 运行期每帧记录该天体的"自然位置/速度"（`lastPos` / `lastVel`），再把位置改写为你选定的几何上的点
  —— 所以任何模式都可以随时切回、不会累积漂移。
- 单向前进用 `(起算时刻, 起点, 初速)` 三元组积分；画环回放用 `loopSamples`（角度, 半径，相对父天体）。

**抗版本变化**：全部通过名字/签名反射取类型与成员，不用编译期引用，SFS 1.5 / 1.6 均可。

---

## 注意

- 改写轨道是**全局性**的：目标星球上的一切（引力、日食、轨道机动规划）都会跟着变。
  建议先在自定义存档里试验。
- 三角形不是闭合的开普勒轨道，**不存在"轨道参数"可以回推** —— 退出本模组后该星球会回到自然轨道。
- `DrawLoop` 的采样点在屏幕上取，`PixelToMeter` 必须按当前游戏缩放调准，否则画出来的环会被放大/缩小。

## 安装与构建

```
Mods/SFSTriangleOrbit/SFSTriangleOrbit.dll
```

```bash
dotnet build -c Release
```

最低游戏版本 **1.0**。

## 许可

MIT © 2026 ukbb1 —— 见 [LICENSE](LICENSE)。
