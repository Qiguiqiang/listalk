# Windows 桌面摄像头候选：与本地预览分开验收

**支持范围**：自有 x64 DirectShow 视频捕获源，目标为可选择 64 位 DirectShow 视频输入的桌面应用。例如配套实机检查可以用 OBS 的「视频采集设备」。不是通用内核驱动，不声称支持 x86、ARM64、Windows Camera、UWP、Media Foundation 专用应用或所有 Teams/浏览器版本。没有把已有的 Windows 11 Media Foundation 原型作为完成项。

**使用**：正常音频配对→电脑点「手机摄像头」→手机选定本机并授权→检查 LisTalk 预览已经有画面。可选 MSI 独立安装，仅安装时由用户允许 Windows 提权；安装完成时手机仍不开摄像头。需要输出给别的软件时，才在预览里点「供桌面应用使用」，然后在目标软件选择 **LisTalk Phone Camera**。再次点「停止桌面输出」只停止对外输出；关闭电脑预览、手机停止/离开 app 或断开则同时停止共享。外部应用选中设备不会触发手机拍摄。未安装时保留预览，禁用桌面输出按钮并解释原因。卸载方式：Windows「已安装的应用」→「LisTalk Desktop Camera (64-bit DirectShow)」；先关闭正在使用摄像头的外部应用。

**安装边界**：MSI 使用声明式表项，将本项目的 DLL 放在系统 Program Files 的 LisTalk/Camera，注册本组件的唯一 COM CLSID 和视频输入类别下的本组件实例；没有安装服务、内核驱动或执行自定义提权脚本，不覆盖类别、不指向用户可写的客户程序目录。设备名机器可枚举，但每个登录用户的画面通道彼此隔离：Local 会话、用户 SID 专属命名、DACL 仅该用户、拒绝复用预先创建的同名映射。未明确共享、撤回、超过 1.5 秒无新帧时输出黑帧。这不是同一用户下不同应用之间的隔离；停止共享不会删除外部应用已经收到或主动保存的画面。即使 MSI 已卸载，已开启的桌面输出仍可从预览按钮立即停止。手机 LAN 传输仅适用于可信局域网，并非端到端加密。

**画面**：给 DirectShow 的固定格式是 640×480、12fps、RGB24。以原始比例排布，横竖方向和前摄镜像单独处理，不能声称手机实测达到 12fps 或 1080p。当前应用内预览仍取手机协商尺寸。

## 质量门槛

1. Linux 回环：见 PHONE-CAMERA-zh.md，真实 Kotlin 分片器→UDP→C# 解码 11 项。
2. 运行 DLL 内同一帧处理代码：`c++ -std=c++17 windows-native/DirectShowCamera/PixelChecks.cpp -o /tmp/pixels && /tmp/pixels` 验证方向、颜色、比例、镜像、超时和撤回清屏。
3. Windows 2022 x64 VS 开发命令行（Windows SDK、WiX Toolset 3，WIX 指向安装目录）：运行 `windows-native/DirectShowCamera/build.ps1`，以真实 Windows Filter Mapper 生成 FilterData，构建原生 DLL、独立 DirectShow 消费者测试、声明式 MSI。在一次性 VM 中运行 `verify-isolated-msi.ps1`：记录其他所有视频设备的稳定实例标识（仅枚举，不打开）→安装→核对其他设备清单与基线完全一致，且自有设备恰好一个→按视频类别枚举、匹配组件 CLSID 和友好名称→绑定公开捕获针脚、协商格式、接任意桌面应用可用的 IMemInputPin→真实合成彩帧、暂停/恢复、失活黑帧→卸载→自有设备为零，其他实例清单与基线相同（若无其他设备，则只验证该空清单保持不变）。该测试不打开任何物理相机。
4. 只有 Windows 作业「Desktop camera (synthetic COM acceptance)」实际绿灯才会生成 workflow artifact。它没有发版/自动更新权限。发布应再对 MSI 做项目正式发布签名（不分发密钥），并验证签名、更新与卸载；Linux 生成的测试 DLL 不是已验收安装包。
5. Windows 真机：安装前记录原摄像头列表；安装后检查原设备均未消失，只有一个新名字；手机授权后在支持 DirectShow 的 **64 位**独立客户程序打开，实拍取景，检查原摄像头未受影响、颜色方向正确、关闭共享外部变黑、不自动重开；最后卸载恢复列表。云端编译不代替这一步。

参考：[Microsoft DirectShow 注册表布局](https://learn.microsoft.com/en-us/windows/win32/directshow/layout-of-the-registry-keys)、[设备枚举](https://learn.microsoft.com/en-us/windows/win32/directshow/using-the-system-device-enumerator)、[捕获针脚要求](https://learn.microsoft.com/en-us/windows/win32/directshow/pin-requirements-for-capture-filters)、[HKCR 合并规则](https://learn.microsoft.com/en-us/windows/win32/sysinfo/merged-view-of-hkey-classes-root)。后者解释了为什么没有用个人注册表遮住系统视频设备类别。Windows 11 的 [Frame Server 自定义媒体源](https://learn.microsoft.com/en-us/windows-hardware/drivers/stream/frame-server-custom-media-source)是另一套接口；将用户会话的普通具名内存映射交给 LocalService 并不是可靠的跨会话方案，不应通过开放 Everyone 权限来绕过。
