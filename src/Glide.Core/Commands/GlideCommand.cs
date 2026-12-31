namespace Glide.Core.Commands;

/// <summary>
/// Stable semantic actions. Physical input, menus, hotkeys and buttons target these names;
/// feature code must never depend on which physical control triggered the action.
/// </summary>
public enum GlideCommand
{
    None = 0,
    OpenFile,
    OpenFolder,
    RefreshFolder,
    Home,
    PreviousImage,
    NextImage,
    FirstImage,
    LastImage,
    PreviousFolder,
    NextFolder,
    ExploreParentFolder,
    FitImage,
    FitWidth,
    FitHeight,
    ActualSize,
    ToggleFitActual,
    ZoomIn,
    ZoomOut,
    RotateLeft,
    RotateRight,
    FlipHorizontal,
    FlipVertical,
    NewTab,
    CloseTab,
    RestoreClosedTab,
    DuplicateTab,
    NewWindowSameImage,
    DuplicateSessionWindow,
    NextTab,
    PreviousTab,
    SelectTab1,
    SelectTab2,
    SelectTab3,
    SelectTab4,
    SelectTab5,
    SelectTab6,
    SelectTab7,
    SelectTab8,
    SelectLastTab,
    DetachTab,
    CloseWindow,
    ToggleFullscreen,
    StartPauseSlideshow,
    StopSlideshow,
    ToggleImageInfo,
    ClearSelection,
    Settings,
    ToggleAlwaysOnTop,
    ToggleStatusSurface,
    ToggleTransparency,
    ShowContextMenu,
    BrowserBack,
    BrowserForward,
    BrowserUp,
    AddOverlay,
    SaveOverlayLayout,
    LoadOverlayLayout,
    ResetSelectedOverlayZoom,
    BringSelectedOverlayFront,
    CopyImage,
    ExportSelection,
    CopyFile,
    CopyFileName,
    CopyFolderPath,
    CopyFullPath,
    RenameFile,
    DeleteFile,
    OpenContainingFolder,
    Print,
    ExternalProgram1,
    ExternalProgram2,
    ExternalProgram3,
    SaveImage,
    SaveImageAs,
    FitWindow,
    GifPlayPause,
    GifPreviousFrame,
    GifNextFrame,
    // 4.8.0 gesture actions (appended to keep earlier numeric values stable).
    JumpForward10,
    JumpBack10,
    ZoomTo200,
    // 5.0.x master action registry: features that existed only as a button, menu item or gesture
    // (appended so every earlier numeric value, saved in older profiles, keeps its meaning).
    MaximizeRestoreWindow,
    MinimizeWindow,
    ClearOverlays,
    CloseStatusBar,
    NewExplorerTab,
    NewHomeTab,
    OpenFirstImageInFolder,
    ToggleOverlayMode,
    CustomizeTitleBar,
    ShowFolderInWindowsExplorer,
    ResetTransparency,
    ClearRecentHistory,
    CycleRecentHistorySize,
    /// <summary>Flips or cycles a catalogued setting. The setting comes from the registry action, never from the enum.</summary>
    ChangeSetting,
    /// <summary>Quits Glide: every window closes and the process ends (Speed Boost standby and the tray icon do not keep it alive). Appended last to keep every saved numeric value.</summary>
    ExitApplication,
    /// <summary>Browser-style Back in the active tab's history (Explorer folders, images opened from them, Home). Appended (5.0.0).</summary>
    NavigateBack,
    /// <summary>Browser-style Forward in the active tab's history. Appended (5.0.0).</summary>
    NavigateForward,
    /// <summary>Backspace: Back through the tab history when there is a Back step, otherwise Previous image in an image tab, otherwise nothing. Appended (5.0.0).</summary>
    BackOrPrevious,
    /// <summary>Checks GitHub for a newer Glide now and shows the result (Settings status line, the update prompt or a short message). Appended (5.0.1).</summary>
    CheckForUpdates,
    /// <summary>Tab tooltip text one size larger (Small, Medium, Large) and shows the active tab's tooltip. Appended (5.0.3).</summary>
    TabToolTipLarger,
    /// <summary>Tab tooltip text one size smaller. Appended (5.0.3).</summary>
    TabToolTipSmaller,
    /// <summary>Opens the status-bar button customizer (show / hide / reorder groups). Appended (5.0.3).</summary>
    CustomizeStatusBar,
    /// <summary>Settings > Back up and restore: Export (save a .glidebackup file). Appended (5.0.4).</summary>
    ExportGlideBackup,
    /// <summary>Settings > Back up and restore: Import (choose a .glidebackup file, then what to import). Appended (5.0.4).</summary>
    ImportGlideBackup,
    /// <summary>Explorer tab: show the folder (with the selected item selected) in the alternative file manager set in Settings. Appended (5.0.4).</summary>
    ShowInAlternativeFileManager,
    /// <summary>Turns "Loop this folder" on / off for the active tab (overrides "When the last image is reached"). Appended (5.0.7).</summary>
    ToggleLoopFolder,
    /// <summary>Opens Settings at the text overlay placement card for the current tab layout (also right-click on the overlay). Appended (5.1.3).</summary>
    OpenTextOverlaySettings,
    /// <summary>Permanently deletes the current image (no Recycle Bin) after a confirmation. Appended (round 4 G1, 5.1.7).</summary>
    DeleteFilePermanently,
    /// <summary>Explorer tab: Windows properties of the selected item (default of Alt+double-click). Appended (5.1.7, round 4 C3).</summary>
    ExplorerItemProperties,
    /// <summary>Shows or hides the tag sidebar (Explorer tab and picture view); needs Settings > Tags > Enable tags. Appended (5.1.7, issue #4).</summary>
    ToggleTagSidebar,
    /// <summary>Overlay mode: turns "Preserve aspect ratio" on / off (off: the resize handles stretch the picture). Appended (5.1.7).</summary>
    ToggleOverlayPreserveAspect,
    /// <summary>Shows the previous page of the PDF in the viewer (the frame keys do the same while a PDF is open). Appended (5.2.2, issue #6).</summary>
    PdfPreviousPage,
    /// <summary>Shows the next page of the PDF in the viewer. Appended (5.2.2, issue #6).</summary>
    PdfNextPage,
    /// <summary>Undo the last delete: restores items from the Recycle Bin (or cancels a pending delayed delete). Ctrl+Z. Appended (5.2.4).</summary>
    UndoDelete,
    /// <summary>Scroll a zoomed picture (Up / Down by default; left / right unassigned). Appended (5.2.12).</summary>
    ScrollUp,
    ScrollDown,
    ScrollLeft,
    ScrollRight,
    /// <summary>The Windows "Open with" chooser for the current image. Appended (5.2.11).</summary>
    OpenWithDialog
}
