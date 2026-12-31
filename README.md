# 极光 Aurastrap

Roblox 启动器：多开、多账号、版本降级、掉线自动重进、清理内存、FastFlag。支持 Windows 10/11（64 位）。

FastFlag 页带有画质预设和常用开关，每个选项旁的小问号都有说明，也可以手写配置。启动 Roblox 时仍会写 `ClientAppSettings.json` 兜底；极光自己打开的窗口还会自动发现并实时注入当前版本的内存 FastFlag，保存或点预设后立即生效。实时注入完全依靠运行时扫描和类型识别，不使用固定偏移，也不会改动不是极光启动的 Roblox 进程。

- [下载中文版](https://github.com/kismile236/Aurastrap/releases/latest)（`Aurastrap-版本号.zip`）
- 解压后双击 `Aurastrap.exe`。需要 .NET 9 桌面运行时，没装的话会提示下载。
- 账号加密保存在你自己的电脑上，密码只输入到 Roblox 官网。

## English

A Roblox launcher for Windows 10/11 (64-bit): multiple windows and accounts, version downgrade, auto-rejoin, memory cleanup and FastFlags. Download the `-English.zip` file from [Releases](https://github.com/kismile236/Aurastrap/releases/latest). Requires the .NET 9 Desktop Runtime.

The FastFlag page includes quality presets and common toggles, with a small `?` next to every option explaining what it does. Aurastrap still writes `ClientAppSettings.json` at launch as a fallback; for windows it starts itself, it also discovers the current build's memory FastFlags and injects changes live, so saving or picking a preset applies immediately. Live injection relies entirely on runtime discovery and type detection, with no fixed offsets; it never touches Roblox processes that Aurastrap didn't start.

## 自己编译 / Build

需要 [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)，英文版还要 Python 3。
Requires the .NET 9 SDK, plus Python 3 for the English edition.

```powershell
# 中文版 / Chinese
dotnet publish Podstrap.csproj -c Release -p:PublishSingleFile=true -o out\zh

# 英文版 / English
python 英文版\make_en.py out\en-src
dotnet publish out\en-src\Podstrap.csproj -c Release -p:PublishSingleFile=true -o out\en

# 测试（只用临时文件夹和假数据）/ Tests (temporary folders and fake data only)
$env:PODSTRAP_HOME = "$env:TEMP\aura-test\home"; $env:PODSTRAP_ROBLOX = "$env:TEMP\aura-test\roblox"
dotnet run --project Tests
```

自己编译的版本也会从本仓库自动更新，不想要就在设置里关掉。
Your own builds also update from this repository. Turn off Automatic updates in Settings if you don't want that.

## 许可证 / License

[MIT](LICENSE)。第三方组件声明见 / Third-party notices: [THIRD-PARTY-LICENSES.txt](THIRD-PARTY-LICENSES.txt)。

---

By kismile · [discord.gg/rjrhub](https://discord.gg/rjrhub)

Not affiliated with Roblox Corporation.
