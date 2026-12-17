Imports System.ComponentModel

Friend Interface IUIScaleAware
    Sub OnUIScaleChanged()
End Interface

''' <summary>LakeUI 逻辑尺寸控件基类。WinForms 布局引擎和 DeviceLayout 始终使用设备像素。</summary>
<ToolboxItem(False)>
Public Class LakeUserControl
    Inherits UserControl
    Implements IUIScaleAware

    Public Sub New()
        D3D_UIScale.Register(Me)
    End Sub

    Protected Overrides Sub OnDpiChangedAfterParent(e As EventArgs)
        MyBase.OnDpiChangedAfterParent(e)
        If Not D3D_UIScale.Layout(Me).PendingDpi Then OnUIScaleChanged()
    End Sub

    Protected Overridable Sub OnUIScaleChanged() Implements IUIScaleAware.OnUIScaleChanged
    End Sub

    ''' <summary>WinForms 原生布局与绘制坐标，单位为设备像素。</summary>
    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property DeviceLayout As Control
        Get
            Return Me
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property Width As Integer
        Get
            Return GlobalOptions.LayoutOf(Me).Width
        End Get
        Set(value As Integer)
            GlobalOptions.LayoutOf(Me).Width = value
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property Height As Integer
        Get
            Return GlobalOptions.LayoutOf(Me).Height
        End Get
        Set(value As Integer)
            GlobalOptions.LayoutOf(Me).Height = value
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property Left As Integer
        Get
            Return GlobalOptions.LayoutOf(Me).Left
        End Get
        Set(value As Integer)
            GlobalOptions.LayoutOf(Me).Left = value
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property Top As Integer
        Get
            Return GlobalOptions.LayoutOf(Me).Top
        End Get
        Set(value As Integer)
            GlobalOptions.LayoutOf(Me).Top = value
        End Set
    End Property

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)>
    Public Shadows Property Location As Point
        Get
            Return GlobalOptions.LayoutOf(Me).Location
        End Get
        Set(value As Point)
            GlobalOptions.LayoutOf(Me).Location = value
        End Set
    End Property

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)>
    Public Shadows Property Size As Size
        Get
            Return GlobalOptions.LayoutOf(Me).Size
        End Get
        Set(value As Size)
            GlobalOptions.LayoutOf(Me).Size = value
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property Bounds As Rectangle
        Get
            Return GlobalOptions.LayoutOf(Me).Bounds
        End Get
        Set(value As Rectangle)
            GlobalOptions.LayoutOf(Me).Bounds = value
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows ReadOnly Property Right As Integer
        Get
            Return GlobalOptions.LayoutOf(Me).Right
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows ReadOnly Property Bottom As Integer
        Get
            Return GlobalOptions.LayoutOf(Me).Bottom
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property ClientSize As Size
        Get
            Return GlobalOptions.LayoutOf(Me).ClientSize
        End Get
        Set(value As Size)
            GlobalOptions.LayoutOf(Me).ClientSize = value
        End Set
    End Property

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)>
    Public Shadows Property MinimumSize As Size
        Get
            Return GlobalOptions.LayoutOf(Me).MinimumSize
        End Get
        Set(value As Size)
            GlobalOptions.LayoutOf(Me).MinimumSize = value
        End Set
    End Property

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)>
    Public Shadows Property MaximumSize As Size
        Get
            Return GlobalOptions.LayoutOf(Me).MaximumSize
        End Get
        Set(value As Size)
            GlobalOptions.LayoutOf(Me).MaximumSize = value
        End Set
    End Property

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)>
    Public Shadows Property Padding As Padding
        Get
            Return GlobalOptions.LayoutOf(Me).Padding
        End Get
        Set(value As Padding)
            GlobalOptions.LayoutOf(Me).Padding = value
        End Set
    End Property

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)>
    Public Shadows Property Margin As Padding
        Get
            Return GlobalOptions.LayoutOf(Me).Margin
        End Get
        Set(value As Padding)
            GlobalOptions.LayoutOf(Me).Margin = value
        End Set
    End Property

    Public Shadows Sub SetBounds(x As Integer, y As Integer, width As Integer, height As Integer, Optional specified As BoundsSpecified = BoundsSpecified.All)
        GlobalOptions.LayoutOf(Me).SetBounds(x, y, width, height, specified)
    End Sub
End Class
