[English](README.md) | **简体中文**

# 虚拟声卡驱动（未完成）

**不在任何发布版本里，目前对普通用户没有用处。** 它会在 Windows 里添加名为 LisTalkCam 的扬声器和麦克风，但声音还没有和应用接通：放进去的声音哪儿也不去，麦克风发出的是测试音。想在别的软件里把手机当麦克风用，请装 VB-CABLE 这类虚拟声卡。

它是微软官方示例 Simple Audio Sample 改名而来，改动见 [CHANGES.md](CHANGES.md)。

## 如果 2.x 版本在电脑上装过驱动

2.x 的安装程序会往 Windows 的受信任证书里加一张证书，名为 *AirBridge Test Driver Signing (TEST ONLY)*。它的私钥曾经公开在这个仓库里，任何人都能用它给程序签名，并得到这台电脑的信任。请删除它：运行 `uninstall.bat`，或者用管理员身份执行

```bat
certutil -delstore Root 42199589f0508b240cf91799d38b2c2b809f7f6b
certutil -delstore TrustedPublisher 42199589f0508b240cf91799d38b2c2b809f7f6b
```

3.0 起的版本不装驱动，也不装证书。

## 自己试

只在坏了也不要紧的电脑上试，最好用虚拟机。没有微软签名的驱动，只有关掉 Secure Boot 并打开测试模式才能加载，这会降低整台电脑的防护。

1. 安装 Visual Studio 2022（勾选 C++ 桌面开发）和 Windows Driver Kit 10.0.26100。
2. 在固件设置里关闭 Secure Boot。备好 BitLocker 恢复密钥。
3. 运行 `install.bat`。它会编译驱动，用本机生成的密钥签名，打开测试模式，重启一次，然后自己接着装完。

`uninstall.bat` 会移除设备、驱动和证书，并询问是否关闭测试模式。

| 文件 | 用途 |
| --- | --- |
| `src/` | 驱动源码，来源见 `src/UPSTREAM.txt` |
| `devnode/` | 创建和移除设备的小工具 |
| `build-and-sign.bat`、`make-test-cert.ps1` | 由 `install.bat` 调用 |
