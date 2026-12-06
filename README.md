# ThermalWatch Win · 温度哨兵

**在 Windows 桌面查看哪块硬件正在升温，并在告警后回看它当时的负载。**

ThermalWatch Win 是一款开源的本地硬件温度监控工具。日常使用时，置顶悬浮窗会把最值得关注的温度事件放在前面。需要排查时，从悬浮窗或系统托盘打开详细面板，查看传感器、告警和历史曲线。

![ThermalWatch Win 实时概览。演示模式下 CPU 触发持续高温预警](docs/dashboard-demo.png)

*截图中的设备和读数均来自内置演示模式。*

**Windows 11 x64 · 便携运行 · 本地存储 · MIT**

## 30 秒上手

1. 解压 `ThermalWatch-win-x64.zip`，双击 `ThermalWatch.exe`。便携包自带运行时。
2. 在任务栏通知区域找到温度监控图标，从中打开详细面板、暂停采集或退出。悬浮窗可拖动，重启后记住位置。
3. 在「设置」中为选定的传感器配置预警值、严重值与持续时间。首次运行时阈值留空，温度仍会持续采集并保存。

只有源码时，可按下方的「从源码构建」生成便携包。

## 你可以用它做什么

| 场景 | 功能 |
| --- | --- |
| 游戏或渲染时快速看一眼 | 悬浮窗优先显示已确认的高温、热降频和异常温升，并标明仍在计时的阈值越限。传感器失联会单独提示 |
| 分辨峰值和持续高温 | 按传感器设置告警持续时间、恢复回滞和通知冷却，使用 Windows 通知及可选声音提醒 |
| 回看一次过热告警 | 从告警记录打开前后时段，对照同一时间轴上的温度、负载、功耗及可读风扇转速 |
| 排查多盘和偶发问题 | 分盘查看 NVMe 温度及可用的 SMART 警告。按组件筛选历史，自定义时间范围、查看每日统计或导出 CSV |
| 平时让它在后台运行 | 关闭悬浮窗后继续采集。托盘可恢复窗口、重新探测传感器或退出，支持可选登录自启 |

实时卡片可恢复近 10 分钟的历史趋势。历史数据以本机 SQLite 保存，默认保留原始样本 7 天、分钟聚合 90 天、告警 180 天。

## 先试试看

在便携包解压目录运行：

```powershell
.\ThermalWatch.exe --demo
```

演示模式使用虚构设备和独立数据目录。给演示 CPU 配置 **85°C 预警、95°C 严重告警**，持续时间均设为 **4 秒**，即可观察触发、升级和恢复。在「告警记录」中点击「查看异常前后」，可一起查看模拟的负载、功耗和风扇曲线。演示阈值仅供测试界面。

## 硬件覆盖与隐私

CPU、显卡、磁盘、电池、主板、风扇及内存的可用指标取决于硬件、固件、驱动和权限。支持的 NVIDIA 显卡可报告热降频状态，部分联想设备支持经 GameZone WMI 读取温度或风扇转速。遇到访问受限时，可以从托盘尝试「以管理员身份重新启动」。

应用以只读方式采集。预警范围取决于实际可读传感器，传感器缺失会显示不可用。温度规则应依据部件规格配置，悬浮窗无法覆盖无传感器的局部热点。

实时面板仅通过本机回环地址访问，运行时无需云账号。历史、配置和告警保存在 `%LOCALAPPDATA%\ThermalWatch\Data`。反馈问题时，请使用演示截图或清除真实报告里的设备型号、标识符、绝对路径、事件内容和其他身份信息。

## 从源码构建

在 Windows 上安装 **.NET 10 SDK**，从项目根目录运行：

```powershell
.\scripts\Publish.ps1
dotnet run --project tests -c Release
```

构建产物为 `dist\ThermalWatch-win-x64.zip`。在已登录的 Windows 桌面上可用 `dotnet run --project tests -- --desktop` 检查悬浮窗、托盘和 Windows 通知。真实采集复测使用便携目录的 `Verify-Portable.ps1`。详见 [验证指南](VALIDATION.md)。

<details>
<summary>本地 API 与诊断</summary>

- `/api/snapshot`、`/api/devices`、`/api/alerts` 提供实时状态、设备和告警。
- `/api/history` 和 `/api/export` 接受 `sensorId`、`from`、`to`，时间使用 Unix 毫秒。
- 配置、暂停及退出请求使用当前面板会话的 `X-Monitor-Token`。
- 执行 `ThermalWatch.exe --scan scan.json` 可生成本机传感器扫描报告。请先从托盘退出真实采集实例。

[需求与技术设计](DESIGN.md) · [旧版集成参考](HardwareMonitor-Integration.md)
</details>

## 开源许可

项目代码采用 [MIT](LICENSE)。LibreHardwareMonitorLib、.NET、SQLite 等依赖遵循各自的许可证，详见 [第三方声明](THIRD-PARTY-NOTICES.md)。
