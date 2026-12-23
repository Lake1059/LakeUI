Imports Vortice.DirectWrite

Friend Module D3D_TextSupport
    Friend Function Quality() As (GlobalOptions.TextQualityMode, RenderingMode, GridFitMode)
        Return (GlobalOptions.GlobalTextQuality, GlobalOptions.OutlineText.RenderingMode, GlobalOptions.OutlineText.GridFitMode)
    End Function

    Friend Structure FontSnapshot
        Public Face As D3D_D2DInterop.ResolvedTextFont
        Public Pixels As Single
        Public Spacing As (Height As Single, Baseline As Single)

        Friend Sub New(font As Font, dpi As Single, uniform As Boolean)
            Face = D3D_D2DInterop.ResolveTextFont(font)
            Pixels = D3D_D2DInterop.GetDWriteFontSizePx(font, dpi)
            If uniform Then Spacing = D3D_TextMeasureHelper.GetUniformLineSpacing(font, dpi)
        End Sub
    End Structure
End Module
