# SSH Row Status

**Windows x64 · Preview · MIT**

See which SSH ports respond before you connect. This extension places a click-through status dot beside each matching host in the existing VS Code Remote Explorer. It uses a local Windows UI Automation helper. Checks are opt-in and run in the foreground VS Code window, even when the SSH tree is collapsed. No SSH login is attempted.

Build on Windows with `./build.ps1`, install the VSIX from `dist`, then run **SSH 行状态: 启用状态点**. Green indicates a reachable TCP port, red indicates a failed connection, and grey covers pending or skipped checks. The overlay has been tested on a synthetic tree. Real Remote Explorer compatibility still needs verification.

## SSH 行状态

让微软远程资源管理器里的 SSH 列表继续负责展开、连接和打开最近目录。扩展在每一行附近绘制状态点，无需增加第二份主机列表。

## 安装和启用

1. 使用 Windows 10 或 11 的 x64 桌面版 VS Code 1.96 或更高版本。请先安装 [Microsoft Remote - SSH](https://marketplace.visualstudio.com/items?itemName=ms-vscode-remote.remote-ssh)，确认远程资源管理器中能看到 SSH 别名。
2. 从源码构建或取得本项目的 VSIX。按 Ctrl+Shift+P，运行“扩展: 从 VSIX 安装…”（Extensions: Install from VSIX），选中 .vsix 文件。请安装在本机端。需要时按提示重新加载窗口。若曾安装 local-tools 版本，请先卸载旧版，防止重复检测。
3. 在用户设置搜索 sshRowStatus.exclude。如果部分服务器不宜做连通性检查，可以先把它们的完整 Host 别名加入排除列表。
4. 展开远程资源管理器的 SSH 列表。在命令面板搜索“启用状态点”，运行“SSH 行状态: 启用状态点”并确认。也可以点击远程视图标题上的脉冲图标。
5. 等本轮检查完成。鼠标移到行上时，行尾的标记可能向左让出操作按钮的位置。通过命令“SSH 行状态: 查看状态与诊断”查看已匹配的行数、检测结果和耗时。

## 标记含义

| 标记 | 含义 |
| --- | --- |
| 绿色实心圆 | 在超时前建立了 TCP 连接 |
| 红色带横线的圆 | 从本机无法连上端口，包括超时、连接被拒和域名解析失败 |
| 灰色圆点 | 检查中、已排除或没有可靠的直连地址 |

TCP 成功不保证 SSH 认证成功，也不代表可以使用 GPU。红灯有时源于 VPN、路由或防火墙。通过 ProxyJump 或 ProxyCommand 访问的主机会跳过。扩展不会登录主机、发送 SSH 密码或执行配置中的命令。

## 工作方式及限制

这是本地构建、未签名的实验版。安装后默认关闭。启用后会在获得焦点的 VS Code 窗口中启动随包附带的 Windows 辅助程序 Overlay.exe。程序通过 Windows UI Automation 在前台 VS Code 中寻找远程树，按别名匹配可见行，将透明、不获取焦点、鼠标可穿透的标记放在文本旁。无法取得文本边界时，改放到该行右侧。辅助程序只从插件接收窗口进程号、焦点状态、别名与标记状态，不接收登录凭据。

标记是独立的叠加层。它不能更改微软提供的主机节点。如果 Windows 辅助功能没有暴露树或主机文本，或者 VS Code 版本、语言、缩放、远程桌面环境与预期不符，标记可能不显示或偏移。滚动、切换视图时可能有短暂延迟。已测试模拟树、端口、扩展逻辑和辅助程序，未完成真实 VS Code SSH 树的端到端验证。

- 如果没看到状态点，请先让目标 VS Code 窗口处于前台并展开 SSH，然后使用“查看状态与诊断”。若只显示未识别远程树，仍可通过这个命令查看整张状态表。
- 右键原生 SSH 主机行可选择“查看此主机状态”。如果微软扩展的命令参数不含可识别的别名，会显示完整列表，输入别名即可过滤。
- 需要重新读取配置或者重试辅助程序时，请运行“SSH 行状态: 立即刷新”。
- 运行“SSH 行状态: 关闭状态点”可停止后续检查并退出辅助程序。已经发出的连接会在完成或达到超时时结束。卸载时可在扩展面板搜索 SSH Row Status。

## 配置和隐私

采用本机用户设置 remote.SSH.configFile 指定的绝对路径，默认读取用户目录下的 .ssh/config。忽略工作区对检测参数的覆盖。识别显式 Host 别名、常用通配规则、HostName、Port、常见 Include 和 IPv6。相对 Include 路径以主配置目录为基准。只进行静态解析，没有完整实现 OpenSSH 的 Match、环境变量替换、系统配置和动态代理语义。遇到动态选项时可能跳过相关主机。

扩展不会修改 SSH 文件或 VS Code 程序文件，不收集遥测。启用状态和主机排除名单默认不参与 VS Code 设置同步。仅在启用后检查配置中的直连目标，包含面板折叠的主机。VS Code 窗口失焦后暂停下一轮检查。域名解析和 TCP 连接可能留下网络记录。请仅对有权检查的主机使用。

| VS Code 用户设置 | 默认值 | 用途 |
| --- | --- | --- |
| sshRowStatus.enabled | false | 是否运行 |
| sshRowStatus.interval | 60 | 两轮检查的间隔秒数，范围 15 至 3600 |
| sshRowStatus.timeout | 3000 | 单台主机超时毫秒数，范围 500 至 15000 |
| sshRowStatus.exclude | [] | 不检查的别名数组，例如 ["bastion", "prod-db"] |

## 从源码构建

仓库根目录和发行压缩包的 source 目录均含完整 JavaScript、C#、自动化测试和构建脚本。离线构建无需 npm install。构建需要 Windows 10 或 11 x64、.NET Framework 4.8、PowerShell 和 Node.js 22 或更高版本。

在 build.ps1 所在目录的 PowerShell 运行以下命令。构建脚本会运行 Node 测试和短暂的模拟树测试，编译辅助程序，将 VSIX 和源码包输出到 dist 目录。测试使用虚构 SSH 配置和本机回环端口。

```powershell
.\build.ps1
```

已安装微软 @vscode/vsce 的维护者也可用 `./build.ps1 -UseVsce -PublisherId <publisher-id>` 打包。请将占位符替换成你在 Marketplace 管理页确认的发布者 ID。此命令仅构建 Windows x64 预发布包，不会上传。构建脚本会将编译好的辅助程序放在扩展根目录，请使用脚本生成的 VSIX。

## 反馈

请在 [Issues](https://github.com/SDUM-Liu/ssh-row-status/issues) 提供 Windows、VS Code、Remote Explorer 版本及显示缩放比例。若附截图，请遮住主机名、地址、用户名和路径。请勿提交真实 SSH 配置或密钥。

源码采用 [MIT 许可证](https://github.com/SDUM-Liu/ssh-row-status/blob/main/LICENSE.txt)。

## 参考

- [VS Code 树视图 API](https://code.visualstudio.com/api/extension-guides/tree-view)
- [Windows UI Automation](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-obtainingelements)
- [Windows 分层窗口](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features)
