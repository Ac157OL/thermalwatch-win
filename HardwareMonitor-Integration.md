# Hardware Monitor v1.0 — 软件功能与集成说明

> 面向 Windows 10/11 的本地硬件状态监控模块。本文档用于将现有监控软件作为子模块集成到其他桌面软件、系统工具或统一监控平台中。本文描述当前已实现功能及建议扩展，不代表建议功能已经实现。

## 1. 项目定位

- **目标**：实时采集计算机硬件运行状态，发现异常高温、设备故障迹象和历史硬件错误。
- **运行平台**：Windows 10/11，Python 3；原始开发及验证环境为 Windows 11、Python 3.12。
- **功能边界**：只读监控，不执行烤机、超频、风扇控制、BIOS 修改、电源配置变更或驱动安装。
- **交互方式**：Windows EXE 启动器启动 Python 后端并自动打开默认浏览器；支持无浏览器后台运行。
- **数据安全**：HTTP 服务仅监听本机回环地址，不向互联网发送数据。

## 2. 整体架构

```mermaid
flowchart TD
    A[Windows EXE / 上层软件] --> B[monitor.py 采集服务]
    B --> C[Windows 原生 API / SMBIOS]
    B --> D[NVIDIA nvidia-smi]
    B --> E[NVMe SMART / 电池 IOCTL]
    B --> F[PnPUtil / PowerShell 事件日志]
    B --> G[可选 LHM / OHM WMI]
    C --> H[统一 JSON 状态快照]
    D --> H
    E --> H
    F --> H
    G --> H
    H --> I[本地 HTTP API]
    I --> J[dashboard.html 浏览器界面]
    I --> K[其他软件后端或桌面客户端]
```

### 2.1 文件结构

| 文件 | 职责 |
| --- | --- |
| HardwareMonitor.exe | C# 编译的 Windows GUI 启动器，查找 Python 并启动后端 |
| Launcher.cs | EXE 启动器源代码 |
| monitor.py | 硬件采集、数据整合、历史缓存及本地 HTTP 服务 |
| dashboard.html | HTML/CSS/JavaScript 监控面板，含温度曲线、提醒、CSV 导出及停止按钮 |
| Start-Monitor.cmd | CMD 备用启动入口 |
| README.md | 基本安装及使用说明 |

EXE 不是完全独立可执行程序，运行时需要 Python 及同目录的 monitor.py、dashboard.html。集成时可以只复用采集后端，不依赖原图形界面。

## 3. 硬件监控能力

| 模块 | 现有指标 | 数据来源 |
| --- | --- | --- |
| CPU | 型号、逻辑线程数、总使用率；可选核心温度及功耗 | 注册表、GetSystemTimes；可选传感器 |
| GPU | NVIDIA 显卡型号、温度、利用率、功耗、显存总量/占用、驱动版本、P-State | nvidia-smi |
| RAM | 可见物理内存容量、剩余容量、使用率、插槽、型号、标称速率 | GlobalMemoryStatusEx、SMBIOS Type 17 |
| SSD | NVMe 名称、综合及内部传感器温度、磨损、备用空间、严重警告位、通电时间、介质错误、异常关机次数、错误日志计数、历史高温累计分钟 | DeviceIoControl，NVMe SMART/Health log |
| 电池 | 电量、是否接入交流电、型号、厂商、设计/满充/剩余容量、健康度、循环次数、电压、充放电功率、可用时的温度 | GetSystemPowerStatus、Battery IOCTL |
| 主板 | 整机型号、主板产品型号、BIOS 版本、关键设备识别及启动状态 | 注册表、PnPUtil |
| 外设 | USB、网卡、蓝牙、声卡、显示设备、控制器、键鼠等枚举；当前 PnP 问题查询 | PnPUtil |
| 可选传感器 | 温度、风扇转速、功耗、电压、负载；取决于设备及监控工具支持 | LibreHardwareMonitor / OpenHardwareMonitor WMI |
| 系统事件 | 最近 7 天 WHEA、CPU 固件限速、GPU 驱动、Kernel-Power 异常关机、磁盘、PnP 驱动、Display 相关日志 | PowerShell Get-WinEvent |

### 3.1 后端函数映射

| 函数 | 功能 |
| --- | --- |
| get_gpu() | 获取 NVIDIA 显卡指标 |
| get_disks() | 枚举可访问的物理磁盘并读取 NVMe SMART |
| get_battery() | 读取当前电池与供电信息 |
| memory() / times() / mem_slots() | 内存状态、CPU 时间计数、SMBIOS 内存插槽 |
| get_devices() | 设备分类枚举、启动/停止计数及问题查询文本 |
| get_events() | 相关日志按事件源及 ID 聚合 |
| optional_sensors() | 读取现有 LHM/OHM WMI 传感器 |
| collect() | 后台循环采集，维护统一状态及历史 |
| snapshot() | 线程安全的 JSON 状态序列化 |

## 4. 服务运行方式

默认地址：`http://127.0.0.1:8765/`

```powershell
# 常规启动，自动打开浏览器
python .\monitor.py

# 集成到其他软件时建议使用，不弹出浏览器
python .\monitor.py --no-browser

# 只采集一次，输出 JSON 后退出
python .\monitor.py --once
```

常规及无浏览器模式会一直运行，直到停止服务或退出进程。首次采集需要等待；端口已被相同服务占用时会复用现有服务并打开浏览器（当前版本即使传入 --no-browser 也会在此分支打开浏览器，集成时应先探测 /health）。

### 4.1 采集频率

- 后端目标间隔约 5 秒，采集耗时可能拉长实际间隔。
- 可选 WMI 传感器每 6 个采样周期查询一次。
- 设备列表及系统事件每 12 个采样周期查询一次。
- 原始浏览器界面每 3 秒请求一次最新快照。
- 历史温度保存在内存中，最多 360 个采样点。退出后不保存；CSV 导出由原始前端实现。

## 5. HTTP API 接口（当前版本）

| 方法 | 路径 | 返回/用途 |
| --- | --- | --- |
| GET | / | HTML 监控面板 |
| GET | /health | 文本 HardwareMonitorLocal/1，用于识别服务 |
| GET | /api/status | UTF-8 JSON 监控快照 |
| POST | /api/stop | 停止服务，需携带合法 X-Monitor-Token |

当前停止令牌由进程启动时随机生成，注入原面板 HTML 中，不是固定值。上层软件应优先管理自己创建的后端子进程，不应硬编码令牌。服务校验 HTTP Host，接受 127.0.0.1:8765 和 localhost:8765。当前未开放跨域 CORS，不应直接暴露到公网或局域网。

### 5.1 状态快照结构

启动尚未完成时：

```json
{"ready": false, "history": []}
```

以下仅为**结构示例**，数值不是实时状态。实际字段可能缺失或为 null，数组长度不固定。

```json
{
  "ready": true,
  "time": "2025-01-01T12:00:00",
  "machine": {"model":"Example Computer","board":"Example Board","bios":["EXAMPLE-1"],"cpu":"Example CPU","threads":8,"slots":[]},
  "cpu": 12,
  "memory": {"total":8,"free":4,"load":50},
  "gpu": [{"name":"Example GPU","temp":40,"util":10,"power":5,"total":4096,"used":512,"driver":"0.0.0","pstate":"P8"}],
  "disks": [{"id":0,"name":"Example NVMe","smart":true,"temp":32,"sensors":[32],"critical":0,"spare":100,"wear":0,"hours":10,"unsafe":0,"media":0,"errors":0,"warn_minutes":0,"critical_minutes":0}],
  "battery": {"percent":50,"ac":true,"temp":null,"design":50000,"full":45000,"cycles":10,"health":90,"name":"Example Battery","manufacturer":"Example Vendor","capacity":22500,"voltage":12,"power":5},
  "devices": {"started":3,"stopped":0,"parsed":true,"problems":"示例查询文本","classes":{}},
  "events": [],
  "sensors": [],
  "issues": [],
  "history": [{"time":"2025-01-01T12:00:00","cpu":null,"gpu":40,"ssd":32,"battery":null}]
}
```

### 5.2 字段与单位

| JSON 路径 | 含义及单位 |
| --- | --- |
| ready / time | 首次数据是否准备好；本地时间 ISO 字符串（无时区） |
| cpu | CPU 总使用率，百分数 0–100，不是温度 |
| machine.slots[].mb / speed | 内存容量 MB、SMBIOS 标称速率 MT/s，不代表当前实际运行速率 |
| memory.total/free/load | 系统可见容量 GiB、可用 GiB、使用率 % |
| gpu[].temp/util/power | ℃、%、W |
| gpu[].total/used | 显存总量及占用，MiB |
| disks[].temp/sensors | 综合温度及内部传感器温度，℃ |
| disks[].critical | NVMe Critical Warning 原始位掩码；0 表示没有设置警告位 |
| disks[].smart | 是否成功读取 NVMe SMART |
| disks[].spare/wear | 可用备用空间 %、已使用寿命估计 %；wear 可能超过 100，不是故障概率 |
| disks[].hours/unsafe/media/errors | 通电小时、异常关机计数、介质错误计数、错误日志计数 |
| disks[].warn_minutes/critical_minutes | 历史警告/临界高温累计分钟 |
| battery.design/full/capacity | 容量，mWh（除以 1000 转 Wh） |
| battery.percent/health | 剩余电量 %、满充容量相对设计容量 % |
| battery.voltage/power/temp | V、W、℃；功率正负为系统报告的充放电方向，0 是有效数值 |
| battery.ac/cycles | 是否接入交流电；累计循环次数 |
| sensors[] | Name、SensorType、Value、Identifier、Parent；类型决定单位（Temperature ℃、Fan RPM、Power W、Voltage V、Load %） |
| events[] | source、id、count、latest、message；最近 7 天聚合记录 |
| devices.classes | 按设备类分组的名称及状态 |
| devices.problems | PnPUtil 问题查询原始文本，不是布尔字段 |
| history[] | 每个采样点的时间及 CPU、首块 GPU、所有 SSD 最大温度、电池温度，单位 ℃ |
| issues[] | 当前采集周期捕获的异常信息；不是完整的错误审计日志 |

**处理规则**：缺失、null、空数组或读数失败表示未获取到数据，不能当作 0℃、0 错误或正常。CPU 温度从 history 最新一项的 cpu 字段获取；顶层 cpu 为负载百分数。非 NVMe 磁盘可能只有名称且 smart 为 false。

## 6. 集成方案

### 6.1 推荐方案：独立采集服务 + 统一主软件界面

保留现有 monitor.py，在新软件后端启动并管理子进程。等待 /health 和 ready=true，再以约 3–5 秒频率获取 /api/status。上层软件可复用数据，重新设计自己的监控面板。

```python
import json
import subprocess
import sys
import time
import urllib.request
from pathlib import Path

root = Path(r"C:\path\to\HardwareMonitor")
base = "http://127.0.0.1:8765"
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
process = None

def request(path):
    with opener.open(base + path, timeout=3) as r:
        return r.read()

def is_monitor_running():
    try:
        return request("/health") == b"HardwareMonitorLocal/1"
    except OSError:
        return False

try:
    if not is_monitor_running():
        process = subprocess.Popen(
            [sys.executable, str(root / "monitor.py"), "--no-browser"],
            cwd=root,
            creationflags=subprocess.CREATE_NO_WINDOW,
        )

    for _ in range(60):
        try:
            status = json.loads(request("/api/status"))
            if status.get("ready"):
                break
        except (OSError, ValueError):
            pass
        time.sleep(1)
    else:
        raise TimeoutError("监控服务未准备就绪")

    print("CPU 使用率:", status.get("cpu"))
    print("GPU:", status.get("gpu", []))
    print("SSD:", status.get("disks", []))
finally:
    # 只终止本示例自己启动的进程；持续监控时将生命周期交给主软件
    if process is not None and process.poll() is None:
        process.terminate()
        process.wait(timeout=5)
```

示例适用于 Windows/Python 宿主，可按实际框架改写为 C#、Electron、Qt 等。前端处于其他 Origin 时，使用上层软件后端代理或桌面进程 IPC；不要假定直接跨域 fetch 一定可用。使用独立进程可降低与宿主 GUI 线程、依赖的耦合。

### 6.2 深度集成：复用采集函数

若新软件同样采用 Python，可重构 monitor.py 中的采集函数为独立 provider 模块，通过宿主定时任务调用，不需要启动 HTTP 服务。注意将有耗时的系统查询放入工作线程、规范化缺失值、统一异常处理，并避免重复启动多个采集循环。

### 6.3 直接展示原页面

在上层桌面软件使用 WebView 或默认浏览器加载本地地址。原版页面已有响应式深色界面、实时温度曲线、设备列表、历史日志、阈值设置及 CSV 导出。此方式改动最少，但界面与宿主软件风格可能不同，且原页面的停止按钮会关闭共享采集服务。

## 7. 温度提醒策略

原界面的默认观察阈值如下（可在当前页面临时调整）：

| 指标 | 黄色提醒 | 红色提醒 |
| --- | ---: | ---: |
| CPU | 85℃ | 95℃ |
| GPU | 80℃ | 90℃ |
| SSD 最高温 | 65℃ | 75℃ |
| 电池 | 45℃ | 55℃ |

上述仅为软件默认的可调观察阈值，并非各硬件厂商规定的安全上限，不能作为继续使用的安全保证。当前仅实现界面颜色变化，没有自动关机、声音、系统通知或阈值持久化。日志、SMART 严重警告与温度应分别判断，不要把设备被识别等同于完全健康。

## 8. 局限与后续扩展

### 当前局限

- CPU 核心温度、主板供电温度、风扇实时转速及电池内部温度依赖可访问的硬件传感器，Windows 不一定直接提供。
- LHM/OHM 仅是可选 WMI 数据源，当前软件未捆绑、安装或自动启动这两个项目，也未保证管理员权限下所有传感器都可读取。
- NVIDIA 显卡依赖 nvidia-smi，暂未实现 Intel/AMD 显卡的专用采集。
- 目前仅对支持协议的 NVMe 磁盘直接读取 SMART，不支持完整 SATA SMART。
- PnP 文本解析目前适配英/中文；其他语言可能无法解析。没有日志不代表没有物理故障。
- 采集窗口为当前会话；没有常驻数据库、后台定时自启动或断电后历史恢复。
- 监控不能测量每个 MOSFET、电容、电感的温度和漏电状况，不能通过正常识别或传感器读数排除电路短路。
- 若发现异常烫手、焦糊味、冒烟、鼓包或异响，应停止使用并断开外部电源，由专业维修人员检查。

### 建议二次开发方向（尚未实现）

1. 将采集器、数据模型、告警引擎、持久化和 UI 解耦，作为主软件的独立 Hardware 模块。
2. 将 LHM 等传感器接入改为可配置 provider，按对应许可证要求集成；支持更多 CPU/GPU/主板传感器。
3. 通过 SQLite 等本地数据库保存时间序列，增加长期历史、峰值及温度持续超限时长统计。
4. 为传感器添加不可用、过时、读取失败、正常、警告和严重等明确状态；设置告警持续时间及回滞，避免瞬时读数反复报警。
5. 增加多 GPU、多电池和 SATA/NVMe 异构磁盘支持，统一标识、单位及设备关联。
6. 增加主软件控制的启动、退出、端口配置、托盘及通知机制，不自动暴露服务到外部网络。
7. 增加接口版本、采集时间戳、每个 provider 的状态、单元测试与仿真测试数据。

## 9. 实机验证范围

设备覆盖取决于硬件、驱动和访问权限。验证可涵盖温度、功耗、SMART、电池和系统事件，以及启动、状态和停止接口。

## 10. 交付与复用原则

本文件是当前软件的技术总结和集成接口说明，不是独立可运行的监控程序。实际集成时请同时保留原始软件包中的 monitor.py；如果复用界面或 EXE，再保留对应文件。原始 Python 采集后端为 Windows 专用、自带标准库实现。
