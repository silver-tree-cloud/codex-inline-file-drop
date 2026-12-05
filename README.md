# Codex 句中文件拖放

一个 Windows 桌面辅助程序。在 Codex 中输入文字时，可以从文件资源管理器把文件直接拖到字间，显示为本地文件标签。

[下载 Windows 安装程序](https://github.com/silver-tree-cloud/codex-inline-file-drop/releases/download/v3.0.0/CodexInlineDrop-Setup-v3.0.0.exe) · [中文 PDF 说明书](https://github.com/silver-tree-cloud/codex-inline-file-drop/releases/download/v3.0.0/CodexInlineDrop-Guide-zh-CN.pdf) · [v3.0.0 发行版](https://github.com/silver-tree-cloud/codex-inline-file-drop/releases/tag/v3.0.0)

## 安装与使用

适用于 Windows 10 和 Windows 11，需要已安装 Codex 桌面版。

1. 双击安装程序。它会检测本机 Codex 并填写默认目录，也可以点「浏览」自选位置。
2. 打开 Codex，首次点击辅助程序里的「框选 Codex 输入框」，框住能够打字的区域，避开底部按钮。
3. 从资源管理器把文件拖到正文中的目标位置，输入区亮蓝色时松手。可以一次拖入多个文件。检查草稿后手动发送。

商店版 Codex 的默认安装位置在它的用户数据目录。关闭最后一个 Codex 桌面窗口时，拖放程序会退出。Windows 登录时启动的轻量监视进程负责在下次打开 Codex 时启动它。窗口大小和缩放一致时会恢复上次框选的位置。

## 故障排查与卸载

- 文件显示在文字上方时，确认辅助程序已运行，再从资源管理器拖到正文，等输入区亮蓝色时松手。
- 窗口布局变化后，右击 Windows 通知区域中的辅助程序图标，选择「重新框选输入框」。若文件标签显示异常，可在设置中选择「插入完整路径」。
- 重新运行下载的安装程序，点击「卸载现有版本」，即可移除辅助程序和 Windows 登录启动项。

## 从源码构建

在 Windows PowerShell 中运行以下命令。脚本使用 Windows 的 .NET Framework C# 编译器，生成并自检 CodexInlineDrop.exe。

    powershell.exe -NoProfile -File .\build.ps1
