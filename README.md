# Codex 多开管理器

Windows 本地管理器，使用独立的 CODEX_HOME、Electron userData 和 LOCALAPPDATA 启动多个官方 Codex 窗口。

## 跨实例查看对话

在左侧点击“查看对话”，粘贴 `codex://threads/…` 或 Codex 复制出来的 Markdown 链接，点击“查看”。管理器在本机受管理实例的现有会话和归档中查找对话，并显示所属实例、标题以及用户与 Codex 的可见文字。如果多个实例有同一条记录，可在下拉列表选择。查看为只读，无需启动存有该对话的实例。

也可通过 `CodexMulti.exe --view-thread "codex://threads/…"` 打开查看器。

## 刷新模型

点击卡片“刷新模型”更新单个实例，或点击顶部“刷新全部模型”。API Key 实例读取自己的 `/models`（必要时尝试 `/v1/models`），使用 Codex 自带元数据及本机最新模型元数据生成独立模型目录；ChatGPT 实例通过官方 CLI 查询自己的模型列表，不复制登录凭据。图片专用模型不会加入聊天模型列表。

刷新后可在“编辑”的模型下拉框直接选择，新模型无需逐个手填；仍支持手动输入自定义模型名。刷新保留当前选用的模型、Key、聊天及其他配置。运行中的 Codex 在重启后读取新列表，管理器会显示配置待重启，不会自动结束任务。列表接口报错时保留上次成功的列表。更换服务地址、Key 或复制实例后，需要为新来源重新刷新。

本机已将多开管理器与新实例数据迁入 `D:/Codex/Multi`；原 `%LOCALAPPDATA%/CodexMulti` 是兼容用的目录链接。后续新实例直接创建在 D 盘。源码仍在 `D:/Work/Tools/CodexMulti`。

独立迁移助手 `D:/Codex/Migration/Move-CodexToD.ps1` 用于在 Codex 完全退出后迁移原账号、聊天、运行时、Codex 文档目录及官方应用包。官方应用包通过 Windows 的 `Add-AppxVolume` / `Move-AppxPackage` 迁移，需要 UAC 管理员确认。数据先复制并校验，再保留旧路径链接；原始备份留在 `D:/Codex/Migration/Originals`。助手须由 Explorer 独立启动，避免 Codex 退出时连同助手一起终止。迁移结果写入 `D:/Codex/Migration/status.json` 和 `migration.log`。

## 安装与使用

运行 `powershell -NoProfile -ExecutionPolicy Bypass -File ./Install.ps1`。更新前从托盘退出管理器，已启动的 Codex 无需退出。安装位置为 `%LOCALAPPDATA%/CodexMulti/app`，桌面入口为“Codex 多开管理器”。

新建实例时选择 ChatGPT 或 API Key。API Key 需填写完整服务地址和模型；ChatGPT 在新窗口内完成官方登录。同一账号可建立多个实例，但每个 ChatGPT 副本必须分别登录，不复制 OAuth 刷新令牌。

CC Switch 导入只读打开 `~/.cc-switch/cc-switch.db`，读取 `providers` 中的 Codex 配置。只提取供应商字段，不复制旧的 MCP 和 IPC 路径。重复导入同一个供应商更新其已有卡片；要独立副本请使用“复制”。

管理器关闭进入托盘，托盘退出不会停止 Codex。卡片上的“停止”在确认后完全退出指定实例：先请求正常关闭，若仍驻留则结束其进程树，并核对已捕获的后台进程均退出；聊天和登录保留。正在执行的任务会中断，其他实例继续运行。移出列表保留数据。

## 原双开接入

个人实例直接接入 `.codex-personal` 及原界面、运行时目录。旧公司仍在运行时，管理器禁止迁移，也不停止旧窗口。完全退出旧公司后点击“迁移旧公司”。

迁移复制公司数据并通过 SQLite backup API 获取数据库一致副本，校验聊天数量和数据库完整性；修改副本内的绝对路径；Git 工作树保留原物理位置。成功后才切换旧桌面入口和启动脚本。原 `.codex` 仍供 CC Switch 使用，不再与受管理的公司实例共用配置。

备份在 `%LOCALAPPDATA%/CodexMulti/backups`。回滚时先退出新公司和管理器，再运行 `%LOCALAPPDATA%/CodexMulti/Rollback.ps1`。只恢复旧入口，不删除新数据；回滚不会将迁移后新聊天自动合并回旧公司数据。

## 共用内容与凭据

`%LOCALAPPDATA%/CodexMulti/shared/AGENTS.md` 和 `shared/skills` 为共用指令与自定义技能来源。修改后可手动同步，或在实例下次启动时同步；运行中的会话可能需新建聊天才重新加载。内置 `.system` 技能和插件缓存由各自 Codex 管理，不统一复制。

管理器的供应商秘密字段使用当前 Windows 用户的 DPAPI 加密。Codex 的 API Key 按官方兼容格式写入实例 `auth.json`，该文件仍包含明文凭据，目录 ACL 限制为当前用户和 SYSTEM。不要将实例数据目录、原 CC Switch 数据库或认证文件提交到 Git。

## 开发与验证

需要 .NET 10 SDK：`dotnet build`，发布：`dotnet publish -c Release -r win-x64 --self-contained true`。

`CodexMulti.exe --self-test <报告绝对路径>` 运行合成夹具测试，不修改原双开数据。覆盖 DPAPI、真实子进程环境隔离、TOML 保留与运行时路径清除、CC Switch 只读导入、历史路径迁移和工作树保留、旧 PID 校验。

快捷入口：`--launch <实例ID>`、`--copy <实例ID>`、`--import-api`、`--export [实例ID]`。实例列表在 `instances.json`，没有明文 Key。单实例启动互斥，管理器单进程通过当前用户专用命名管道接收快捷方式请求。

多开依赖当前 Codex 内部 userData/runtime 接口，升级后每次新启动会先检查兼容标记；在用旧版本窗口不被自动停止。
