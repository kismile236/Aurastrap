# 极光 Aurastrap

Roblox 启动器：多开、多账号、版本降级、掉线自动重进、清理内存、FastFlag。支持 Windows 10/11（64 位）。

- [下载中文版](https://github.com/kismile236/Aurastrap/releases/latest)（`Aurastrap-版本号.zip`）
- 解压后双击 `Aurastrap.exe`。需要 .NET 9 桌面运行时，没装的话会提示下载。
- 账号加密保存在你自己的电脑上，密码只输入到 Roblox 官网。

## English

A Roblox launcher for Windows 10/11 (64-bit): multiple windows and accounts, version downgrade, auto-rejoin, memory cleanup and FastFlags. Download the `-English.zip` file from [Releases](https://github.com/kismile236/Aurastrap/releases/latest). Requires the .NET 9 Desktop Runtime.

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

[MIT](LICENSE)。用到的其他项目见 / Third-party notices: [THIRD-PARTY-LICENSES.txt](THIRD-PARTY-LICENSES.txt)

---

By kismile · [discord.gg/rjrhub](https://discord.gg/rjrhub)

Not affiliated with Roblox Corporation. Memory cleanup is based on [MemoryCleaner](https://github.com/Y-ASLant/MemoryCleaner) (MIT).
