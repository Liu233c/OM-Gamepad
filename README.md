# OM-Gamepad

将 **Osmo Mobile** 云台通过 Windows 原生蓝牙直连电脑，映射为标准 **Xbox 360 虚拟游戏手柄**（.NET 11 Native AOT 单文件，免装运行时）。

> [!WARNING]
> **设备兼容性说明**
> 本项目目前仅在 **Osmo Mobile SE** 上完成实机调试与验证。受各代 Osmo Mobile 固件协议与按键定义差异影响，**无法保证在其他云台型号上正常工作**。

同系列 Android 视觉追踪项目：[OM-Tracker](https://github.com/Liu233c/OM-Tracker)

## 使用步骤

1. 安装虚拟手柄驱动：[ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)（未安装时程序仍可启动，但仅运行在蓝牙监听模式）。
2. 断开手机与云台的蓝牙连接。
3. 云台磁吸夹需夹持适当配重物体（如手机或配重块）并正常开机，避免触发云台空载待机保护；连上后可按 `[S]` 让电机休眠。
4. 前往 [Releases](https://github.com/Liu233c/OM-Gamepad/releases) 下载运行 `OM-Gamepad-win-x64.exe`（可按 `Win+R` 输入 `joy.cpl` 测试按键）。

## 默认映射

运行中按 **`[K]`** 可自定义任意按键并自动保存（配置文件位于 `%LOCALAPPDATA%\OmGamepad\keymap.ini`）：

| 云台控件 | 默认映射 | 说明 |
| :--- | :--- | :--- |
| 物理摇杆 | Xbox 左摇杆 | 模拟量无级输出 |
| 变焦滑杆（上 / 下） | Xbox A | 上下推均触发，推住保持 |
| 拍摄 / 录制键 | Xbox LT（左扳机） | 支持单击短按与长按持续触发 |
| 切换键 | Xbox Y | 点按 |
| 后部扳机 | Xbox RT（右扳机） | 按住保持，毫秒级响应 |

## 快捷键

- `K`：自定义按键映射（支持一键恢复默认）
- `S`：电机休眠 / 唤醒
- `I`：查看连接状态、电量与姿态
- `T`：自检当前虚拟手柄映射
- `V`：开关摇杆坐标日志
- `D` / `C`：开关蓝牙差分抓包 / 重置基准
- `R`：重新扫描设备（平时启动与断线会自动快速重连上次设备）
- `Q`：断开并退出

## 已知固件限制

- **需配重夹持**：云台未夹持配重物体进入待机保护时，固件会屏蔽除摇杆外的相机按键上报；正常开机连上后按 `[S]` 休眠电机即可。
- **按键延时差异**：摇杆和后部扳机为毫秒级实时响应；录制键、切换键、变焦滑杆因云台固件自带单击/长按/双击/防误触判定，存在约 150–250 ms 的固有延迟。
- **切换键不支持长按**：云台固件仅为切换键定义了单击与双击，长按不会发送蓝牙数据包。

## 本地构建

需要 Windows 10/11 (x64)、[.NET 11 SDK](https://dotnet.microsoft.com/)（AOT 编译需安装 Visual Studio C++ 生成工具）：

```powershell
# 直接运行
dotnet run -c Release

# 编译 Native AOT 单文件
dotnet publish OmGamepad.csproj -c Release -r win-x64 -p:PublishAot=true -p:OptimizationPreference=Size -p:DebugType=none
```

## 开源协议

本项目基于 [GNU AGPLv3](LICENSE) 开源。
