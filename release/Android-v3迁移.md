# Android v3：首次并装与后续升级

| | 已安装的 2.x | 新 3.x |
|---|---|---|
| Android 包名 | `com.qi.phoneaudiobridge` | `com.qiguiqiang.listalk` |
| 首次安装 | 无须卸载、清数据或改签 | 手动安装已发布的正式签名 APK；桌面图标为 **LisTalk 3** |
| 客户端检查的地址 | `main/update.json` → `android` | `main/update-v3.json` → `androidV3` |
| 对讲 | 现有配对不变 | 停止旧版的音频服务，再打开新版，授权麦克风、重新配对 |
| 失败时 | 可继续用旧版 | 先在新版点停止服务，再打开旧版；不用卸载任一端 |

新版不读旧版沙盒，不使用共享 UID，不复制配对 token，不转移旧权限。新身份初次启动会在自己的私有存储中产生新的设备 ID。允许并装不等于允许两个服务同时占用同一麦克风、UDP 端口。局域网 UDP 消息和协议版本 2 保持不变，手机版本如实报告为 3.x。旧 Windows 2.3.2 将软件版本号差异显示为警告，不因该差异拒绝握手；无需用新版假装旧版本。应在实际 Windows 收发音频、重新配对、再次启动和旧版回切后再大规模部署。

## 构建和签发（互相独立）

1. 源码发布配置在 `app/src/v3/ReleaseChannel.kt`。同一次 v3 签发要锁定源码 commit、版本名及递增 versionCode。v3 与 legacy 共用 Kotlin 与资源；构建时保留 Kotlin/R 命名空间，生成新 Android manifest、显式组件名与独立 provider。提供 JDK 17、Kotlin 1.9.24 (`KOTLINC`)、Android 平台 34 和 Build Tools 34.0.0 (`ANDROID_HOME`)。
2. `bash tools/test_android_channels.sh && bash tools/run_jvm_tests.sh && bash build-android-v3.sh`。该入口**只产生对齐的未签 APK**，没有 debug 密钥回退。未签文件位于 `build-manual/v3/`，不可作为安装交付。
3. 记录已审查 unsigned 文件的 SHA-256。签名者通过秘密管理器注入 `LISTALK_ANDROID_KEYSTORE_PATH`、`LISTALK_ANDROID_KEY_ALIAS` 和 `LISTALK_ANDROID_KEYSTORE_PASSWORD`（本证书 store/key 同密码）。在输出目录运行：
   ```sh
   python3 release/sign_android_v3.py build-manual/v3/LisTalk-Android-v3.0.0-unsigned.apk ./LisTalk-Android-v3.0.0.apk "$APPROVED_UNSIGNED_SHA256"
   ```
   指纹固定为 `E0:BB:6E:76:49:D5:73:7F:F7:AF:91:AF:8F:7C:39:D5:EC:C0:FE:9F:2E:62:F9:15:70:F5:AB:32:36:37:75:9C`。此入口核对已审 unsigned SHA、包名、版本、对齐、单一新签名和签名前后的 APK 载荷；不会生成密钥或覆盖旧签名。再用相同参数加 `--verify` 可无密钥复核。勿用旧版验签工具签 v3；勿把密钥、密码写入仓库、日志或安装包。
4. GitHub 可推送 `release/android-v3` 触发无密 prepare，或在同一分支手动 prepare。要手动 sign，须先在**默认分支**登记 `.github/workflows/sign-android-v3.yml`（只登记工作流不发布 APK）。核对 prepare 工件文件和 SHA 后，以同一源码 commit 的 prepare run ID 和外部复核的 SHA 调度 `sign`。环境 `android-release-signing` 必须仅允许该发布分支，限制分支写入者，可用时启用环境审核者；三个环境 secret 为 `LISTALK_ANDROID_KEYSTORE_B64`、`LISTALK_ANDROID_KEYSTORE_PASSWORD`、`LISTALK_ANDROID_KEY_ALIAS`。签名作业不重新编译，不接收任意制品地址，不自动发布、不更新清单。

## 发布 v3 新渠道

仓库里的初始 `update-v3.json` 明确为 `unpublished`，不虚构正式包地址或 SHA。新包的默认清单位置在 **main**，仅在实验分支添加文件不会切换线上渠道。首次可手动安装正式签名包。确认 tag 指向已审 commit、正式签名、包身份、真机安装/后续覆盖及公开 URL 字节后，只在 **update-v3.json** 切换为以下结构（示意；不是可发布清单）：

```json
{
  "channel": "listalk-android-v3",
  "packageName": "com.qiguiqiang.listalk",
  "state": "published",
  "androidV3": {
    "version": "3.0.0",
    "url": "https://github.com/Qiguiqiang/listalk/releases/download/android-v3.0.0/LisTalk-Android-v3.0.0.apk",
    "sha256": "<实际公开可下载且已独立验签的 APK 的 SHA-256>",
    "notes": "<真实变更说明>"
  }
}
```

旧客户端识别的是 `android`，不能识别 `androidV3`。新客户端只接受归属新渠道的清单、固定 GitHub Release 路径和正确 SHA；邀请系统安装前，还核对归档的包名、版本、递增 versionCode 和与自身一致的签名。安装最终由 Android 及用户批准，绝非静默安装。**禁止把新签名/新包名 APK 写入旧 `update.json.android`**；旧 Windows 继续查询 `update.json.windows`，不必因为手机迁移而发布 Windows 驱动或安装包。若要在旧 PC 上取消软件版本差异提示，后续调整 Windows 的兼容性提示，而不是改协议或伪造版本。
