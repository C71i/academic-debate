# 论室 · 学术 AI 讨论

面向 Windows 的本地学术讨论桌面软件。用户可以配置多个 AI 角色，围绕研究选题、方法和实验设计开展独立作答、轮流讨论与辩论，并保存、检索和导出讨论过程。

## 技术

- WinUI 3、C#、.NET 8，目标 Windows 10 19041 及以上、x64。
- 通过兼容 OpenAI Chat Completions 的 API 接入模型；各角色可分别配置模型和服务。
- SQLite 保存讨论与配置，Markdown 保存阶段记忆和导出文档；API 密钥使用 Windows DPAPI 加密。
- 支持文本和 DOCX 资料分段分析；PDF、Office、EPUB 和图片解析可选使用本机 MinerU 4.x。

## 目录

- `winui-prototype/`：WinUI 3 应用源码和便携版发布脚本。
- `installer/`：Windows 安装程序源码和打包脚本。

## 构建

在 Windows x64、安装 .NET 8 SDK 和 Windows App SDK 构建依赖后：

```powershell
cd winui-prototype
./publish.ps1
```

生成安装程序：

```powershell
cd installer
./build-installer.ps1
```

脚本会将发布输出写入 `publish/`；构建产物、本地附件缓存、数据库和用户配置不会纳入源码仓库。安装包可以作为 GitHub Release 附件单独分发。

## 使用提示

- 使用 AI 功能需要自行配置模型服务及 API 密钥，模型服务可能按其规则计费。
- 密钥由当前 Windows 用户账户保护；换电脑或账户后需重新录入。
- MinerU OCR 为可选本机依赖，需要单独安装和配置。
- 本仓库当前不附带开源许可证。源码公开不代表授予复制、修改或再分发权限；如需开放复用，作者应另行选择并添加许可证。
