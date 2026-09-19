# 一键构建并安装「三角形混沌轨道」mod 到 SFS
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Definition
$game = "D:\xiazai\Spaceflight Simulator\Spaceflight Simulator Game"

Write-Host "==> 构建 SFSTriangleOrbit"
dotnet build "$root\SFSTriangleOrbit.csproj" -c Release -v minimal
if ($LASTEXITCODE -ne 0) { throw "构建失败" }

$src = "$root\bin\Release\netstandard2.1\SFSTriangleOrbit.dll"
$dst = "$game\Mods\SFSTriangleOrbit"
New-Item -ItemType Directory -Force -Path $dst | Out-Null
Copy-Item $src "$dst\SFSTriangleOrbit.dll" -Force
# 0Harmony 通常已由游戏/Managed 提供；若启动报缺 HarmonyLib，再取消下一行注释
# Copy-Item "$game\Spaceflight Simulator_Data\Managed\0Harmony.dll" "$dst\0Harmony.dll" -Force
Write-Host "==> 已安装到 $dst"
Write-Host "==> 启动 SFS，进入飞行世界，打开地图视角即可看到目标星球（默认 Moon）沿三角形运动。"
Write-Host "==> 想换星球：编辑 Main.cs 顶部 TargetCodeNames；想更混沌：把 PrecessionRate 设成非零小值后重新构建。"
