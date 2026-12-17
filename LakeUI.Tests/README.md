# LakeUI.Tests

需要 Windows、.NET 11 SDK 和可用的 D3D 后端。测试通过 WinForms 消息、原生状态及 GPU 回读验证行为，不截图、不判断实际显示节拍。每条命令启动独立进程。

```powershell
dotnet build LakeUI.Tests -c Release
dotnet run --project LakeUI.Tests -c Release --no-build
```

无参数执行基础回归：控件布局和输入、GPU 局部呈现与背景依赖、GPU 缓存预算与资源生命周期、跨 STA 刷新队列。其余按功能分组，完整参数见 `--help`：

| 参数 | 覆盖 |
| --- | --- |
| `--list-drag DX11` 或 `--list-drag DX12` | 单选、多选下的左右拖拽区域、百分比与固定宽度、四种界面缩放、同组排序和选中状态保持 |
| `--dialog-layout DX11` 或 `--dialog-layout DX12` | 对话框在高 DPI 和运行时倍率切换下的按钮位置、命中与返回值 |
| `--dpi-layout DX11` 或 `--dpi-layout DX12` | PerMonitorV2 下对比原生布局、停靠、锚定、边距、尺寸约束、预设倍率、动态挂载及延迟创建页面的面板尺寸和 Padding |
| `--ui-scale DX11` 或 `--ui-scale DX12` | 全控件逻辑尺寸往返、模拟 WM_DPICHANGED、隐藏页、动态挂载、锚定与标题栏、四种文字质量的 GPU 字节对照 |
| `--designer-preview default\|DX11\|DX12\|runtime` | 设计器后端选择和首帧 |
| `--first-display DX11\|DX12\|DX12-layer\|native\|fallback` | 首帧解除隐藏、后端切换与回退 |
| `--tab-backdrop DX11\|DX12` | 标签页缓存、跨窗背景和脏区 |
| `--frame-recovery DX11\|DX12` | 批次合并、句柄重建、GPU 帧恢复；DX12 同时验证可选缓存释放及重建、移动文本缓存和串行／并行 Atlas 像素一致性 |
| `--scroll-chrome DX11\|DX12` | 窗口边框、折行与预取、滚动输入、局部重绘、呈现背压；DX12 含小数滚动装饰和选区 |
| `--textbox-prefix DX11\|DX12` | 单独验证文本框前缀布局、输入与绘制 |
| `--render-workers DX11\|DX12` | 后台预算、撤销与过期结果、列表及控件准备、阴影；Markdown 在 DX11 组，图表在 DX12 组 |
| `--scroll-fractional-selection` | 单独回读 DX12 多行选区：位移、总覆盖、共享像素行与一行脏区 |

边框用离屏窗口验证应用描边与 DWM 请求。`UseSystemBorder` 仍默认关闭，测试不验证 DWM 最终裁切。

## 实际滚动诊断

一次性基准已退役，历史结果见 [渲染线程调研](RenderThreading.md)。需要排查实屏问题时，运行同机、同会话的普通 Demo，在实际负载下滚动并正常关闭。使用新的输出路径，避免将采集文件留在源码树内：

```powershell
$trace = Join-Path $env:TEMP ('lakeui-scroll-' + [guid]::NewGuid() + '.csv')
dotnet run --project LakeUI.Demo -c Release -- --render-backend=dx12 --scroll-probe "--frame-timeline=$trace"
./LakeUI.Tests/Measure-FrameTimeline.ps1 -Path $trace
```

具备 ETW 权限时，可在启动 Demo 前另开终端采集：

```powershell
PresentMon.exe --process_name LakeUI.Demo.exe --v1_metrics --qpc_time --output_file "$env:TEMP\lakeui-presentmon.csv" --terminate_on_proc_exit
./LakeUI.Tests/Measure-FrameTimeline.ps1 -Path $trace -PresentMonPath "$env:TEMP\lakeui-presentmon.csv"
```

保留原始 QPC 和 dropped 记录。脚本只匹配同一进程、唯一成功的 Present 调用及对应文本框 Atlas 提交；缺样和歧义计为未知。离屏回读及应用发布间隔均不能证明掉帧或撕裂。分析器自测：`./LakeUI.Tests/Test-Measure-FrameTimeline.ps1`。
