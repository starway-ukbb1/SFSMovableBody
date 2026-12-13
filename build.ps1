# 构建并安装「可动天体」mod 到 Spaceflight Simulator 1.7
param(
    [Parameter(Mandatory = $true)]
    [string]$GameDir
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Definition

Write-Host "==> 构建 SFSMovableBody"
dotnet build "$root\SFSMovableBody.csproj" -c Release -v minimal "-p:GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "构建失败" }

$src = "$root\bin\Release\netstandard2.1\SFSMovableBody.dll"
$dst = Join-Path $GameDir "Mods\SFSMovableBody"
New-Item -ItemType Directory -Force -Path $dst | Out-Null
Copy-Item $src "$dst\SFSMovableBody.dll" -Force
Write-Host "==> 已安装到 $dst"
