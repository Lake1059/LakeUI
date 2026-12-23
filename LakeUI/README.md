## 湖界 LakeUI - NuGet

LakeUI 是专为 WinForms 项目设计的一套精致交互控件，以我的昵称命名，官方中文名称 “湖界”。主打简单易用、精致美观、高度定制、高效性能，新手强推。

### 绘制质量

原有选项默认值保持不变：`GlobalSSAA` 与控件级 `SuperSamplingScale` 默认仍为 `OFF`，`GlobalTextQuality` 默认仍为 `ClearType`，`GlobalAntialiasMode` 为 `PerPrimitive`，毛玻璃下采样倍率与图表密集数据跳过策略也保持原默认。质量改进直接落实到绘制路径：DX11 / DX12 的控件图片缩放统一使用三次卷积采样，D2D GaussianBlur 使用 Quality 优化档；需要 Outline、SSAA 或更低毛玻璃下采样倍率时，仍可按原有选项显式启用。`PixelPictureBox` 在放大检视像素时保留最近邻采样以保证像素边界准确。

### 运行时缩放与尺寸单位

**升级已有项目时，先检查手写布局代码。** LakeUI 控件的常用尺寸属性现在读写逻辑尺寸。固定的设计值直接赋给控件，已经算好的设备像素通过 `DeviceLayout` 读写。即使 `UIScale` 为 `1`，高 DPI 下这两种数值也会不同。

在 UI 线程设置 `GlobalOptions.UIScale` 即可调整界面倍率，默认值为 `1`，范围为 `0.25` 到 `8`。每个窗口的实际缩放比例为 `窗口 DPI / 96 × UIScale`。切换倍率时，LakeUI 会重新布局并刷新与尺寸相关的缓存。应用可监听 `GlobalOptions.UIScaleChanged` 更新倍率显示。

```vb
' 假设窗口为 120 DPI，按钮尺寸不受停靠或自动大小约束。
GlobalOptions.UIScale = 1.25F
ModernButton1.Size = New Size(128, 32)
Dim logicalWidth = ModernButton1.Width               ' 128
Dim pixelWidth = ModernButton1.DeviceLayout.Width    ' 200 = 128 × 120 / 96 × 1.25
GlobalOptions.UIScale = 1.0F                         ' 恢复系统比例，按钮宽度为 160 像素
```

#### 同一控件的两种读写方式

| 访问方式 | 单位 | 适用场景 |
| --- | --- | --- |
| `ModernPanel1.Width`、`ModernPanel1.Padding` | 逻辑尺寸 | 设计值、固定边距、控件之间按逻辑尺寸计算 |
| `GlobalOptions.LayoutOf(Me).ClientSize` | 逻辑尺寸 | 按设计尺寸设置窗体，或在参数类型为 `Control` 的通用方法中读写逻辑值 |
| `ModernPanel1.DeviceLayout.Bounds` | 设备像素 | 使用窗体客户区、鼠标坐标或实际测量结果进行布局 |
| `Me.ClientSize`、`Me.Padding`（`Me` 为 WinForms 窗体） | 设备像素 | 获取窗体当前的可用空间 |

`Width`、`Height`、`Size`、`ClientSize`、`Location`、`Bounds`、`Left`、`Top`、`Right`、`Bottom`、`Padding`、`Margin`、`MinimumSize`、`MaximumSize` 和 `SetBounds` 都遵循上述规则。**访问时的变量类型决定单位。** 例如，声明 `Dim c As Control = ModernButton1` 后，`c.Width` 返回设备像素，`GlobalOptions.LayoutOf(c).Width` 返回逻辑宽度。通过 `Panel`、`UserControl` 等 WinForms 基类访问时同理。

#### 迁移手写布局

- 固定尺寸去掉手动乘上的 `DeviceDpi / 96` 或 `UIScale`。例如，设计内边距为 10 时，直接写 `ModernPanel1.Padding = New Padding(10)`。
- `ClientRectangle`、`DisplayRectangle`、鼠标事件坐标和屏幕坐标使用设备像素。手动分栏、定位菜单或嵌入原生窗口时，计算和赋值要使用相同的单位。`UltraDetailListView` 的列宽也按设备像素计算。
- 常规填充优先使用 `Dock = DockStyle.Fill`。需要手动布局时，可以在父容器的 `Layout` 事件中使用当前可用区域。

```vb
' ModernPanel1 未停靠，占窗体可用区域的左半边。
Private Sub Form1_Layout(sender As Object, e As LayoutEventArgs) Handles Me.Layout
    If ModernPanel1 Is Nothing Then Return
    Dim area = Me.DisplayRectangle
    ModernPanel1.DeviceLayout.Bounds = New Rectangle(area.X, area.Y, area.Width \ 2, area.Height)
End Sub
```

`ThisIsYourWindow` 的标题栏高度、边框和按钮尺寸按逻辑单位设置。附加后，窗体 `Padding` 已包含标题栏和边框占用的像素，`DisplayRectangle` 已扣除这部分空间。若已有底部圆角兼容布局，保留 `GetRoundedBottomExtraInset` 返回的像素预留，最终矩形写入 `DeviceLayout.Bounds`。把像素矩形直接赋给 LakeUI 控件的 `Bounds` 会再次缩放，可能导致标题栏下方出现空带或页面超出客户区。

逐屏 DPI 项目建议使用 `PerMonitorV2` 和 `AutoScaleMode.Dpi`，并保留与设计时 DPI 一致的 `AutoScaleDimensions`。系统 DPI 变化时让 WinForms 处理停靠、锚定、边距和尺寸约束。延迟创建的嵌入窗体也沿用 WinForms 已完成的自动缩放，无需在切页时再次缩放整页。

包含 LakeUI 控件或附加了 `ThisIsYourWindow` 的窗口自动参与缩放。普通窗口保持屏幕位置，最大化和全屏窗口在还原后应用新尺寸。

### 文本框渲染

文本框静止与平滑滚动时统一使用通用 `DrawText` 管线，不再切换到低分辨率的移动字形遮罩。当前文字质量模式、Outline 参数、字形栅格相位与超采样倍率在滚动全程一致。透明背景、浮点目标或超采样下，DX12 仅在支持的区域使用 ClearType。

### 选择 Visual Studio 设计器的渲染后端

在使用 LakeUI 的 WinForms 项目 `.vbproj` 或 `.csproj` 中添加以下配置。

```xml
<PropertyGroup>
  <LakeUIDesignerBackend>DX12</LakeUIDesignerBackend>
</PropertyGroup>
```

可选值为 `DX11` 和 `DX12`。项目省略该属性时，设计器使用 `DX11`。保存项目文件后，关闭并重新打开解决方案，让 VS 启动新的设计器进程并读取配置。

设计时，LakeUI 使用所选 GPU 后端离屏绘制控件，将结果读回到 WinForms 绘图表面。选中框、调整手柄、对齐线和工具箱拖拽预览框均由 WinForms 设计器原生绘制。预览按 SDR 显示。运行时仍由 DirectComposition 直接呈现，不执行这次回读。

通过 NuGet 安装 LakeUI 时，NuGet 会自动导入包内的 `buildTransitive/LakeUI.targets`。通过 `ProjectReference` 引用 LakeUI 源码并配置设计器后端时，请导入仓库中的 `LakeUI/Build/LakeUI.targets`，可参考 `LakeUI.Demo.vbproj`。

GitHub：https://github.com/Lake1059/LakeUI

LakeUI 是收费软件，要在任何公开的项目中使用，请查阅 GitHub README 和销售平台以选择并购买合适的许可证。企业请联系以定制订阅价格。
