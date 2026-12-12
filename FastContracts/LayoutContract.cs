namespace FastContracts {
  /// <summary>The pure window calculation requested from Core.</summary>
  public enum LayoutOperation {
    Place, Scale, FinishPlacement, MinimumHeight, ResizeResults,
    ToggleResults, FixedWindowScale, AnchorResults, AdjustManualScale,
    CenterLegacyWindow, CenterMonitorWindow, ConstrainedResultHeight, SettingsWindowHeight,
    FitWindowPane, NoteEditorSize, DefaultWindowScale
  }

  public struct LayoutRect {
    public int Left { get; set; }
    public int Top { get; set; }
    public int Right { get; set; }
    public int Bottom { get; set; }
  }

  /// <summary>Only geometry and own-UI measurements needed for one typed layout decision.</summary>
  public sealed class LayoutState {
    public LayoutOperation Operation { get; set; }
    public LayoutRect Target { get; set; }
    public LayoutRect Own { get; set; }
    public LayoutRect Screen { get; set; }
    public LayoutRect LastScreen { get; set; }
    public LayoutRect CurrentScreen { get; set; }
    public bool InitializeExtents { get; set; }
    public int MinLeft { get; set; }
    public int MinTop { get; set; }
    public int MaxRight { get; set; }
    public int MaxBottom { get; set; }
    public int MouseX { get; set; }
    public int MouseY { get; set; }
    public bool RecentMouse { get; set; }
    public double InputHeight { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    public double WindowLeft { get; set; }
    public double WindowTop { get; set; }
    public double PreliminaryWindowTop { get; set; }
    public double FinalWindowTop { get; set; }
    public double ActualWidth { get; set; }
    public double ActualHeight { get; set; }
    public double SurfaceMarginTop { get; set; }
    public double MaxHeight { get; set; }
    public double LimitLeft { get; set; }
    public double LimitTop { get; set; }
    public int MinimumMargin { get; set; }
    public bool Visible { get; set; }
    // 0: no own-UI mutation; 1: mouse anchor; 2: normal margin; 3: constrained scroll.
    public int Action { get; set; }
    public bool MirrorTarget { get; set; }
    public double Ratio { get; set; } = 1;
    public double ManualScale { get; set; }
    public int ScaleDelta { get; set; }
    public double MinimumScale { get; set; }
    public double MaximumScale { get; set; }
    public double SystemScale { get; set; } = 1;
    public double DesignWidth { get; set; }
    public double DesignHeight { get; set; }
    public double GridWidth { get; set; }
    public double ScaledWidth { get; set; }
    public double ScaledHeight { get; set; }
    public double InputPanelHeight { get; set; }
    public double CommandsHeight { get; set; }
    public double BorderHeight { get; set; }
    public double ResultHeight { get; set; }
    public double[] ResultHeights { get; set; }
    public double ResultMaxHeight { get; set; }
    public double ResultMinHeight { get; set; }
    public double PanelMinHeight { get; set; }
    public double PanelActualHeight { get; set; }
    public double PreviousResultMaxHeight { get; set; }
    public double MouseAnchorTop { get; set; }
    public double MouseAnchorLeft { get; set; }
    public uint Dpi { get; set; }
    public bool ApplyScale { get; set; }
    public bool ForceScale { get; set; }
    public bool ApplyResultHeight { get; set; }
    public bool MoveToMouseAnchor { get; set; }
    public bool ResetLimits { get; set; }
    public bool ApplyPreliminaryTop { get; set; }
  }
}
