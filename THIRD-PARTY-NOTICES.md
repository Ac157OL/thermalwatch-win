# 第三方软件

- LibreHardwareMonitorLib 0.9.6，MPL-2.0，提交 3d331e3370efb858411f19511373eff65a218701。原始许可见 licenses/LibreHardwareMonitor-LICENSE.txt。[上游源码](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/3d331e3370efb858411f19511373eff65a218701)
- Microsoft.Data.Sqlite 10.0.15 与 .NET 10.0.15，MIT。运行时发行包附带微软许可证与第三方声明。[EF Core](https://github.com/dotnet/efcore/tree/v10.0.15) [运行时](https://github.com/dotnet/runtime/tree/v10.0.15) [ASP.NET Core](https://github.com/dotnet/aspnetcore/tree/v10.0.15) [Windows Forms](https://github.com/dotnet/winforms/tree/v10.0.15)
- SQLitePCLRaw 2.1.13，Apache-2.0。其封装的 SQLite 核心为公有领域软件。[SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw/tree/v2.1.13) [SQLite](https://sqlite.org/copyright.html)
- 其余采集依赖的版本和内容哈希见 src/packages.lock.json。发布包附带第三方许可文件。[DiskInfoToolkit](https://github.com/Blacktempel/DiskInfoToolkit/tree/25319eae5781e75bcf141e844ceab2afe94d40ea) [BlackSharp](https://github.com/Blacktempel/BlackSharp/tree/c70b735c6cec123ee8a046ac4a0bc6c606f52cf0) [RAMSPDToolkit](https://github.com/Blacktempel/RAMSPDToolkit/tree/3b47b960e0830fef344624ad5e389675d5f0a1ce)

发行包采用官方 NuGet 包内的 LibreHardwareMonitorLib 程序集，应用代码通过其公开 API 调用。
