# Cedrus deodara (雪松) Local Private Server

《雪松（Cedrus deodara）》本地单机/研究用私服网关（.NET 10 / C#）、自动化测试套件、协议分析笔记以及免 Root 直连客户端打包脚本。

> 本仓库仅包含服务端源代码、协议文档、游戏配置数据与构建脚本，**不包含**官方游戏客户端 APK、解包资源、签名密钥或个人存档数据。

## 目录结构

```text
.
├── xs_work/
│   ├── server-net/             # .NET 10 服务端主工程（零第三方 NuGet 依赖）
│   │   ├── src/NldServer/      # 游戏网关、业务域服务、协议编解码与内置 GM Web 后台
│   │   ├── tests/              # 单元测试、协议测试与 golden 回归基准
│   │   ├── tools/              # CLI 压测/协议客户端、diff 比对与验收脚本
│   │   ├── build.ps1           # 编译发布至 dist/
│   │   ├── run.ps1             # 本地运行脚本
│   │   ├── start.bat           # 模拟器联调启动脚本（adb reverse + DNAT）
│   │   ├── package_release.ps1 # 制作 win-x64 单文件一键部署包与分发 ZIP
│   │   └── MIGRATION_PY_TO_CS.md
│   ├── capture/                # 运行必需的只读协议初始化资源（S-box、登录回放帧等）
│   ├── server/                 # 纯净游戏配置表（抽卡、商店、养成、热更新配置等）
│   ├── protocol/               # 网关加密、协议与关卡配置分析文档
│   ├── proto/                  # 协议字段与描述符提取记录
│   └── scripts/                # 本地网关启停辅助脚本
└── xs_repack/
    └── build_direct_apk.py     # 基于原版 APK 构建免 Root 直连模拟器客户端脚本（10.0.2.2:32011）
```

## 环境要求

- [.NET 10 SDK](https://dotnet.microsoft.com/)（见 `xs_work/server-net/global.json`）
- Windows PowerShell 5.1+ / PowerShell 7+
- 可选（仅重打包直连 APK 时需要）：Python 3、JDK 21、Android SDK Build-Tools（`zipalign`、`apksigner`）

## 快速开始

### 1. 编译与运行服务端

```powershell
cd xs_work/server-net
.\build.ps1
.\run.ps1 --port 32011 --hold Infinity --variant 3 --node0 300001 --avatar-mode op --exit-mode op,level --battle-mids 120-220 --save 1 --mail-mode 1 --raffle-mode 1
```

默认服务端口：
- 游戏网关：`127.0.0.1:32011`
- 内置 GM Web 后台：`http://127.0.0.1:32080/gm`（热更与 GM 密码配置位于 `xs_work/server/hotupdate.json`）

### 2. 运行测试

```powershell
cd xs_work/server-net
dotnet run --project tests/NldServer.Tests/NldServer.Tests.csproj -c Release
```

### 3. 构建一键部署包（可选）

准备好原版客户端并通过 `xs_repack/build_direct_apk.py` 生成 `xs_repack/direct_signed.apk` 后，可执行：

```powershell
cd xs_work/server-net
.\package_release.ps1 -Version 1.1.0
```

脚本将发布自包含单文件 `NldServer.exe`、复制纯净配置与资源、生成一键启停/GM/安装/重置批处理脚本，并在 `release/` 目录下产出部署包。

## 免责声明

本项目仅供协议学习与本地离线技术研究使用，请勿用于任何商业用途或侵害官方合法权益的行为。
