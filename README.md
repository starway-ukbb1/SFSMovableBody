# SFSMovableBody · 可动天体

Spaceflight Simulator 1.7 模组：让指定天体能被火箭推动，按真实动量守恒改变其轨道。

这不是伪造位置的假轨道——引擎推力反作用会累加到天体轨道速度上，再用 `Orbit.TryCreateOrbit` 重建开普勒轨道。地图轨迹、引力环境与后续演化都跟着真实改变。

## 功能

- 火箭贴地点火时，引擎推力反作用施加到目标天体，改变其轨道速度。
- 面板可设置目标天体 `codeName`（逗号分隔，留空表示全部可推）、贴地阈值、推力放大系数。
- 面板实时显示质量、加速度、累计 Δv 与新轨道参数，并可重置回原始轨道。
- 「扫描当前世界全部星球」按钮列出可推 / 不可推天体及其质量。
- 除太阳外 39 个天体都有 `orbit` + `parentBody`，均可推动；太阳是坐标系锚点，自动跳过且不会报错。
- 卫星会随被推动的父天体一起移动（游戏自身的递归 `GetSolarSystemPosition`）。
- 小行星部件由代码生成，不需要额外的资源包。

## 物理

游戏里 `Planet.mass = g·r²` 是 GM（m³/s²），不是质量；引擎 `GetThrustForce()` 的单位是 kN。统一到国际单位：

```
M    = GM / G                  G = 6.67430e-11
F_N  = F_kN × 1000
J    = F_N × dt
Δv   = -J / M = -F_kN × 1000 × dt × G / GM
```

质量跨度约 15 个数量级：近地小行星约 5e12 kg（几分钟可见变化），月球约 1.6e20 kg，地球约 1.5e22 kg，木星约 4.6e24 kg。严格物理下推动大天体极慢，这是正确的质量依赖，不是 bug；面板的「推力放大」可在 `>1` 时作为游戏化夸张。

## 安装

1. 把 `dist/SFSMovableBody.dll` 复制到游戏目录 `Mods/SFSMovableBody/`（只需这一个 DLL）。
2. 启动游戏，进入飞行场景，打开面板设置目标天体并贴地点火。

依赖：Harmony（游戏自带）。目标游戏：Spaceflight Simulator 1.7。

## 从源码编译

仓库不保存任何本机游戏路径。用参数传入游戏安装目录：

```powershell
.\build.ps1 -GameDir "你的游戏安装目录"
```

或：

```
dotnet build SFSMovableBody.csproj -c Release -p:GameDir="你的游戏安装目录"
```

产物只有一个 `SFSMovableBody.dll`。

## 项目结构

- `Main.cs` — Mod 入口、补丁与面板
- `AsteroidPartFactory.cs` — 代码生成小行星部件
- `AsteroidRocketProxy.cs` / `AsteroidShockwave.cs` — 天体外观与激波辅助实现
- `dist/` — 预编译的单 DLL
- `CHANGELOG.md` — 更新记录

作者：starway。Mod 版本 1.0.0，最低游戏版本 1.7。

## 许可

见 LICENSE。
