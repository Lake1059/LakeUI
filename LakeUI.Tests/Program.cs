using LakeUI;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case []: RunCore(); break;
                case ["--list-drag", "DX11" or "DX12"]: UltraDetailListViewTests.RunDragRegions(args[1]); break;
                case ["--designer-preview", var mode] when mode is "default" or "DX11" or "DX12" or "runtime":
                    DesignerPreviewTests.Run(mode); break;
                case ["--first-display", var mode] when mode is "DX11" or "DX12" or "DX12-layer" or "native" or "fallback":
                    FirstFrameDisplayTests.Run(mode); break;
                case ["--tab-backdrop", "DX11" or "DX12"]: TabBackdropRegressionTests.Run(args[1]); break;
                case ["--frame-recovery", "DX11" or "DX12"]: RunFrameRecovery(args[1]); break;
                case ["--scroll-chrome", "DX11" or "DX12"]: ScrollChromeTests.Run(args[1]); break;
                case ["--textbox-prefix", "DX11" or "DX12"]: ScrollChromeTests.RunTextBoxPrefix(args[1]); break;
                case ["--render-workers", "DX11" or "DX12"]: RunRenderWorkers(args[1]); break;
                case ["--scroll-fractional-selection"]: ScrollChromeTests.RunFractionalSelection(); break;
                case ["--dialog-layout", "DX11" or "DX12"]: DialogLayoutTests.Run(args[1]); break;
                case ["--dpi-layout", "DX11" or "DX12"]: UIScaleTests.RunDpiLayout(args[1]); break;
                case ["--ui-scale", "DX11" or "DX12"]:
                    UIScaleTests.Run(args[1]);
                    MarkdownWorkerTests.RunControls();
                    break;
                case ["--help"]: PrintUsage(); return 0;
                default: PrintUsage(); return 2;
            }
            Console.WriteLine("LakeUI regression checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            LakeUI.Tests options (no arguments runs the core regression suite):
              --list-drag DX11|DX12
              --designer-preview default|DX11|DX12|runtime
              --first-display DX11|DX12|DX12-layer|native|fallback
              --tab-backdrop DX11|DX12
              --frame-recovery DX11|DX12
              --scroll-chrome DX11|DX12
              --textbox-prefix DX11|DX12
              --render-workers DX11|DX12
              --ui-scale DX11|DX12
              --dialog-layout DX11|DX12
              --dpi-layout DX11|DX12
              --scroll-fractional-selection
            """);
    }

    private static void RunCore()
    {
        WindowInitializationTests.RunBackdropBeforeBackendSelection();
        GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D11).GetAwaiter().GetResult();
        GpuCacheBudgetTests.Run();
        UltraDetailListViewTests.Run();
        CheckModernPanelTransparentMode();
        CheckDependencyDirtyMapping();
        RenderingRegression.Run();
        PopupRegressionTests.Run();
        LowCostOptimizationTests.Run();
        RenderBatchRegressionTests.Run();
        ChartCacheRegressionTests.Run();
        RefreshSchedulerThreadTests.RunBatch();
        RefreshSchedulerThreadTests.Run();
    }

    private static void RunFrameRecovery(string backend)
    {
        FrameRecoveryTests.Run(backend);
        if (backend == "DX12")
        {
            FrameRecoveryTests.RunMovingTextCache();
            AtlasParallelTests.Run();
        }
    }

    private static void RunRenderWorkers(string backend)
    {
        if (backend == "DX11")
        {
            ScrollChromeTests.VerifyBudget();
            MarkdownWorkerTests.Run();
            MarkdownWorkerTests.RunImages();
            TileViewportTests.Run();
            ScrollChromeTests.RunScrollStagingBudget();
            WindowInitializationTests.RunShadowWorker();
            WindowInitializationTests.RunShadowSupersede();
            WindowInitializationTests.RunShadowRaster();
            WindowInitializationTests.RunShadowUpload();
        }
        else
        {
            ScrollChromeTests.RunChartWorker();
        }
        ColorDialogWorkerTests.Run(backend);
        PopupRegressionTests.CheckMenuBackdropBudget(backend);
        ListPrefetchTests.Run(backend);
        WindowInitializationTests.RunShadowRegion(backend);
        if (backend == "DX11") BackdropWorkerTests.Run();
    }
}
