# LakeUI.Tests

需要 Windows、.NET 11 SDK 和可用的 D3D 后端。测试通过 WinForms 消息、原生状态及 GPU 回读验证行为，不截图、不判断实际显示节拍。每个顶层命令在独立进程中运行；`--layout` 与 `--all` 会按需启动隔离子进程，避免 WinForms 进程级 DPI 模式互相污染。

```powershell
dotnet build LakeUI.Tests -c Release
dotnet run --project LakeUI.Tests -c Release --no-build -- --help
dotnet run --project LakeUI.Tests -c Release --no-build -- --all DX12
```

## 回归入口

| 参数 | 覆盖范围与关键指标 |
| --- | --- |
| 无参数 / `--core` | 控件生命周期、GPU 缓存预算、局部更新与跨窗背景传播、批次合并、刷新调度和分配量。关键指标：局部/整帧像素一致，稳定依赖清理 0 B 分配，Ponder 悬停局部更新量小于整窗 1/4 |
| `--render DX11\|DX12` | 统一渲染质量门禁与 GPU 呈现。校验 `GlobalOptions` 及控件原默认值未漂移；ModernPanel 图片缩放与显式 cubic 参考最大差 0 且与线性采样可区分；文本框静止与平滑滚动帧在 Outline/ClearType/Grayscale/Aliased、x1/x2/x4 下逐字节一致；静态编辑器四种文字模式与 `DrawText` 逐字节一致。还覆盖标签页背景、帧恢复、窗口圆角和阴影、小数滚动光标与选区、呈现背压、Atlas 重建；DX12 含串/并行 Atlas 像素一致和稀疏拷贝候选 1/2/1/1 |
| `--layout DX11\|DX12` | 逻辑尺寸、WM_DPICHANGED、锚定、停靠、延迟页面、高 DPI 对话框命中与返回值、列表拖拽区、文本框前缀/Markdown 控件。内部以独立进程分别验证常规 UI 缩放和 PerMonitorV2 DPI 布局 |
| `--workers DX11\|DX12` | 后台预算、取消与过期结果、Markdown 与图片、瓦片、分层阴影、色域图、菜单与图表。关键指标：列表滚动 20 次同步截断调用由约 1080 降至约 278 且最终 GPU 像素一致，图表/瓦片/阴影回读一致 |
| `--all DX11\|DX12` | 依次在独立进程中运行 core、render、layout、workers |
| `--startup DX11\|DX12\|DX12-layer\|native\|fallback` | 首帧解除隐藏、后端切换与回退 |
| `--designer default\|DX11\|DX12\|runtime` | 设计器后端选择和首帧 |

原先分散的单控件/单项入口已合并：`--list-drag`、`--dialog-layout`、`--dpi-layout`、`--ui-scale` 进入 `--layout`；`--textbox-prefix` 进入 `--layout`；`--tab-backdrop`、`--frame-recovery`、`--scroll-chrome`、`--scroll-fractional-selection` 进入 `--render`；`--render-workers` 进入 `--workers`。文本框移动字形缓存、滚动预取/暂存预算、富文本预取行等低质量优化已移除，对应的小测试项一并退役；文本框滚动质量由统一渲染门禁持续约束。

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
