# Flick 1.1 GUI source contracts. Static source checks only: WPF rendering, focus order, DPI,
# hardware, gameplay and Discord acceptance are separate (render-ui.yml renders the real views).
# Replaces the Slice 2-6 and Refresh R1/R2/R3-R8 scripts, which asserted the pre-1.1 window
# (ClipList, SettingsWindow, ConnectedFoldersWindow, the tool drawers). The invariants they
# protected that still hold are kept below; the 1.1 shell, shelf, editor and Settings names
# that the render harness and App tests rely on are added.
$ErrorActionPreference = "Stop"
$root = (Get-Item $PSScriptRoot).Parent.FullName
function Read([string]$relative) {
    $path = Join-Path $root $relative
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing required file: $relative" }
    return Get-Content -LiteralPath $path -Raw
}
function Require([string]$source, [string]$pattern, [string]$reason) {
    if ($source -notmatch $pattern) { throw "Flick 1.1 GUI contract FAILED: $reason" }
}
function Forbid([string]$source, [string]$pattern, [string]$reason) {
    if ($source -match $pattern) { throw "Flick 1.1 GUI contract FAILED: $reason" }
}

# ---- Every App XAML file parses as XML ----
$xamlFiles = @(Get-ChildItem -LiteralPath (Join-Path $root "src/LocalClip.App") -Filter "*.xaml" -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' })
if ($xamlFiles.Count -lt 20) { throw "Expected the Flick 1.1 views; found only $($xamlFiles.Count) XAML files" }
foreach ($file in $xamlFiles) {
    [xml]$parsed = Get-Content -LiteralPath $file.FullName -Raw
    if (-not $parsed.DocumentElement) { throw "XAML XML parsing FAILED: $($file.Name)" }
}

$main = Read "src/LocalClip.App/MainWindow.xaml"
$mainCode = Read "src/LocalClip.App/MainWindow.xaml.cs"
$shelf = Read "src/LocalClip.App/Views/ShelfView.xaml"
$shelfCode = Read "src/LocalClip.App/Views/ShelfView.xaml.cs"
$card = Read "src/LocalClip.App/Views/Components/ClipCard.xaml"
$editor = Read "src/LocalClip.App/Views/EditorView.xaml"
$editorCode = Read "src/LocalClip.App/Views/EditorView.xaml.cs"
$dragTile = Read "src/LocalClip.App/Views/Components/DragTile.xaml.cs"
$settingsView = Read "src/LocalClip.App/Views/Settings/SettingsView.xaml"
$settingsViewCode = Read "src/LocalClip.App/Views/Settings/SettingsView.xaml.cs"
$recordingPage = Read "src/LocalClip.App/Views/Settings/RecordingPage.xaml"
$gamesPage = Read "src/LocalClip.App/Views/Settings/GamesPage.xaml"
$audioPage = Read "src/LocalClip.App/Views/Settings/AudioPage.xaml"
$shortcutsPage = Read "src/LocalClip.App/Views/Settings/ShortcutsPage.xaml"
$storagePage = Read "src/LocalClip.App/Views/Settings/StoragePage.xaml"
$sharingPage = Read "src/LocalClip.App/Views/Settings/SharingPage.xaml"
$generalPage = Read "src/LocalClip.App/Views/Settings/GeneralPage.xaml"
$aboutPage = Read "src/LocalClip.App/Views/Settings/AboutPage.xaml"
$toastWindow = Read "src/LocalClip.App/Views/ToastOverlayWindow.xaml"
$toastWindowCode = Read "src/LocalClip.App/Views/ToastOverlayWindow.xaml.cs"
$toast = Read "src/LocalClip.App/Views/Components/FlickClipToast.xaml"
$preview = Read "src/LocalClip.App/Views/DesignSystemPreviewWindow.xaml"
$notify = Read "src/LocalClip.App/Services/FlickNotificationService.cs"
$shareService = Read "src/LocalClip.App/Services/ShareService.cs"
$backdrop = Read "src/LocalClip.App/Services/FlickBackdropService.cs"
$accessibility = Read "src/LocalClip.App/Services/FlickVisualPreferences.cs"
$vm = Read "src/LocalClip.App/ViewModels/MainViewModel.cs"
$vmAudio = Read "src/LocalClip.App/ViewModels/MainViewModel.Audio.cs"
$app = Read "src/LocalClip.App/App.xaml"
$chrome = Read "src/LocalClip.App/Resources/Theme/Flick.Chrome.xaml"
$controls = Read "src/LocalClip.App/Resources/Theme/Flick.Controls.xaml"
$typography = Read "src/LocalClip.App/Resources/Theme/Flick.Typography.xaml"
$trim = Read "src/LocalClip.App/Views/Components/TrimRangeControl.xaml"
$trimCode = Read "src/LocalClip.App/Views/Components/TrimRangeControl.xaml.cs"
$settingsModel = Read "src/LocalClip.Core/Models/Settings.cs"
$clipModel = Read "src/LocalClip.Core/Models/ClipInfo.cs"
$storage = Read "src/LocalClip.Core/Storage/ClipStorage.cs"
$paths = Read "src/LocalClip.Core/Storage/ClipLibraryPaths.cs"
$media = Read "src/LocalClip.Core/Media/MediaProber.cs"
$exporter = Read "src/LocalClip.Core/Media/ClipExporter.cs"
$targets = Read "src/LocalClip.Core/Rules/ShareExportTargets.cs"
$ready = Read "src/LocalClip.Core/Rules/ReadyShareFile.cs"
$naming = Read "src/LocalClip.Core/Rules/ShareExportNaming.cs"
$math = Read "src/LocalClip.Core/Rules/TrimTimelineMath.cs"
$validator = Read "src/LocalClip.Core/Rules/TrimValidator.cs"
$previewPolicy = Read "src/LocalClip.Core/Rules/PlaybackPreviewPolicy.cs"
$audioDefaults = Read "src/LocalClip.Core/Rules/AudioMixDefaults.cs"
$targetRules = Read "src/LocalClip.Core/Rules/CaptureTargetSelectionRules.cs"
$settingsCopy = Read "src/LocalClip.Core/Rules/SettingsPresentation.cs"

# ---- Shell (spec 5.1): one window, custom title bar, native resize and Snap kept ----
Require $main 'Style="\{StaticResource Flick\.Window\}"' "The main window root must use Flick.Window"
Require $main 'MinWidth="720" MinHeight="480"' "Compact window minimum not applied"
Require $main '<WindowChrome\b' "The custom title bar must use WindowChrome (native resize and Snap)"
Forbid $main 'WindowStyle="None"|AllowsTransparency="True"' "The main window must keep real Windows minimize, restore, resize and Snap"
Forbid $mainCode 'DragMove\(\)' "Title-bar dragging must come from WindowChrome, not DragMove"
Require $mainCode 'FlickBackdropService\.TryApplyDarkTitleBar\(this\)' "The window must apply the dark caption on SourceInitialized"
Require $main 'Flick\.Image\.BrandMark' "The title bar must use the embedded full-squircle logo"
Require $main 'x:Name="TxtClipSearch"' "Title-bar search missing"
Require $main 'Delay=180' "Search must debounce"
Require $main 'x:Name="StatusPill"' "Status pill missing"
Require $main 'ContextMenu="\{StaticResource PillMenu\}"' "The status pill needs its chevron menu"
Require $main 'x:Name="BtnRewind"' "Rewind button missing"
Require $main 'x:Name="BtnSaveReplay"[^>]*Content="Save clip"' "Save clip must be the primary title-bar action"
Require $main 'ToolTip="Start replay first"' "Save clip explains why it is disabled while replay is off"
Require $main 'x:Name="BtnNavSettings"' "Settings button missing"
Require $main 'x:Name="BufferBand"' "Horizon band missing"
Require $main 'x:Name="BannerStrip"' "Banner strip missing"
Require $main 'x:Name="ShelfPanel"' "Shelf view missing from the content host"
Require $main 'x:Name="EditorPanel"' "Editor view missing from the content host"
Require $main 'x:Name="WorkspacePageLayer"' "Settings needs the in-window page layer"
Require $main 'x:Name="WorkspacePageHost"' "Settings must be hosted in the main window"
Require $main 'x:Name="RecordingHealthPanel"' "Recording health must stay reachable"
Require $main 'x:Name="DialogLayer"[^>]*Visibility="Collapsed"' "The same-window dialog layer must start closed"
Require $mainCode 'WorkspacePageHost\.Content = page' "Pages must be hosted, not modal"
Require $mainCode 'WorkspacePageHost\.Content = null' "Offscreen pages need disposal"
Require $mainCode 'ReturnToClipWorkspace' "Settings must return to the same workspace"
Require $mainCode 'CancelPendingPreview\(\)' "A hidden editor must cancel pending decoders"
Require $mainCode 'SuspendPlayback\(clearSource: true\)' "A hidden editor must unload MediaElement"
Require $mainCode 'ReleasePosterWhileHidden' "Hiding Flick must release decoded poster resources"
Require $mainCode 'UpdateBackgroundWorkVisibility' "Background work must pause while the window is hidden"
Require $mainCode 'RegisterHotkeys\(\)' "Shortcuts must re-register after a change"
Require $mainCode 'StopCaptureForMicPrivacyAsync' "Turning the microphone off must release the device"
Require $mainCode 'CancelRecordingDiagnosticAndWaitAsync\(\)' "Microphone opt-out must await private-test cleanup"
Require $mainCode 'FlickUninstallLauncher\.TryLaunch' "In-app uninstall must survive"
Require $mainCode 'ClipSavedConfirmed\s*\+=' "The shell must listen for confirmed successful saves"
Require $mainCode 'ReplaySaveFailed\s*\+=' "The shell must surface save failures"
Require $mainCode 'ConfirmTargetReset\s*=' "A source change must confirm the buffer reset"
Require $mainCode 'PreviewNotificationRequested\s*\+=' "The notification preview must be connected"
Forbid $mainCode 'CaptureHost\.ReplaySaved\s*\+=' "Showing success directly from the native callback would bypass index verification"
Forbid $mainCode '(?i)(settings|folders|dialog)\.ShowDialog\(\)' "Settings and folders must not open a modal Window"

# ---- Shelf (spec 5.2) ----
Require $shelf 'x:Name="ShelfRows"' "Shelf rows missing"
Require $shelf 'VirtualizingPanel\.IsVirtualizing="True"' "Shelf rows must virtualize"
Require $shelf 'VirtualizingPanel\.VirtualizationMode="Recycling"' "Shelf containers must be recycled"
Require $shelf 'x:Name="RadioAllClips"' "All chip missing"
Require $shelf 'x:Name="RadioFavorites"' "Favorites chip missing"
Require $shelf 'x:Name="GameChipsHost"' "Game chips missing"
Require $shelf 'x:Name="BtnSort"' "Sort missing"
Require $shelf 'x:Name="BtnImportFolder"' "Import folder entry missing"
Require $shelf 'x:Name="LibraryEmptyState"' "Empty and no-results state missing"
Require $shelf 'x:Name="FirstRunHost"' "First-run setup missing"
Require $shelf 'x:Name="SelectionBar"' "Multi-select actions missing"
Require $shelf 'x:Name="Snackbar"' "Undo snackbar missing"
Require $shelf 'x:Name="QuickLookLayer"' "Quick look missing"
Require $shelfCode 'DragDrop\.DoDragDrop' "Card drag-out must hand Windows the real file"
Require $shelfCode 'TryGetReady' "Card drag must start only with a current share file"
Require $card 'AsyncThumbnail\.Path="\{Binding ThumbnailPath\}"' "Cards must use the bounded asynchronous still loader"
Forbid $card 'DropShadowEffect|BlurEffect' "Repeated cards must not carry shadow or blur effects (lightweight rule)"

# ---- Editor (spec 5.3): one decoder, side panel, Rewind ----
Require $editor 'x:Name="ClipEditorPanel"' "Editor root missing"
Require $editor 'x:Name="VideoPlayer"' "Player missing"
Require $editor 'x:Name="PlayerPoster"' "Lazy poster missing"
Require $editor 'x:Name="PreviewFallbackPanel"' "Playback failure state missing"
Require $editor 'BuildPlayablePreview_Click' "Manual preview copy option missing"
Require $editor 'components:TrimRangeControl' "Single timeline missing"
Require $editor 'RangeCommitted="TrimTimeline_RangeCommitted"' "Trim must save only on commit"
Require $editor 'CanEditClip' "Editing must be gated on export and offline state"
Require $editor 'x:Name="SidePanel"' "Side panel missing"
Require $editor 'x:Name="SharePanel"' "Share section missing"
Require $editor 'x:Name="ExportCapChoices"' "Size presets missing"
Require $editor 'x:Name="CustomCapPanel"' "Custom size must be explicit"
Require $editor 'x:Name="BtnShareCancel"' "Export cancel missing"
Require $editor 'x:Name="ShareDragTile"' "Drag tile missing"
Require $editor 'x:Name="ShareSendToChannel"' "Optional webhook posting must stay available"
Require $editor 'x:Name="AudioPanel"' "Audio section missing"
Require $editor 'x:Name="ClipDetailsPanel"' "Details section missing"
Require $editor 'x:Name="RewindPanel"' "Rewind card missing"
Require $editor 'x:Name="BtnRewindKeep"' "Rewind Keep selection missing"
Require $editor 'x:Name="BtnRewindDiscard"' "Rewind Discard missing"
Require $editorCode 'MediaElement\.Source opens a decoder' "The editor must defer media until playback"
Require $dragTile 'DragRequested' "The drag tile must raise a real drag"
Require $trim 'AutomationProperties\.Name="Trim in handle"' "Keyboard-accessible trim In handle missing"
Require $trim 'AutomationProperties\.Name="Trim out handle"' "Keyboard-accessible trim Out handle missing"
Require $trimCode 'Handle_PreviewKeyDown' "Keyboard trim movement missing"
Require $trimCode 'TimeBox_PreviewKeyDown' "Precise start and end input missing"
Require $trimCode 'RangeCommitted\?\.Invoke' "Trim save only after a user commit"

# ---- Settings (spec 5.4): instant apply, every page ----
Require $settingsView '^\s*<UserControl\b' "Settings must not create another Window"
Require $settingsViewCode 'partial class SettingsView : UserControl' "Settings C# root must match the XAML UserControl"
foreach ($category in @("Recording", "Games", "Audio", "Shortcuts", "Storage", "Sharing", "General", "About")) {
    Require $settingsView ('x:Name="Nav' + $category + '"') "Missing Settings section: $category"
    Read ("src/LocalClip.App/Views/Settings/" + $category + "Page.xaml") | Out-Null
}
Require $settingsView 'x:Name="SettingsScroll"' "Settings needs one page scroller"
Forbid $settingsView 'BtnSaveSettings|BtnCancelSettings' "Settings apply instantly: no Save or Cancel"
Require $recordingPage 'x:Name="RowReplayLength"' "Replay length missing"
Require $recordingPage 'x:Name="RowCaptureSource"' "Capture source missing"
Require $recordingPage 'x:Name="RestartNote"' "The replay-restart note missing on Recording"
Require $gamesPage 'x:Name="RowAutoStart"' "Automatic replay switch missing"
Require $gamesPage 'x:Name="DetectedGamesList"' "Detected games missing"
Require $gamesPage 'x:Name="GameProfilesList"' "Per-game settings missing"
Require $audioPage 'x:Name="RowSeparateGameAudio"' "Separate game audio switch missing"
Require $audioPage 'x:Name="RowMicrophone"' "Microphone switch missing"
Require $audioPage 'x:Name="GameLevelFill"' "Live game level missing"
Require $shortcutsPage 'x:Name="ChipSaveClip"' "Save clip shortcut missing"
Require $shortcutsPage 'x:Name="ChipToggleReplay"' "Start or stop replay shortcut missing"
Require $shortcutsPage 'x:Name="ChipMarkMoment"' "Mark moment shortcut missing"
Require $shortcutsPage 'x:Name="ChipRewind"' "Rewind shortcut missing"
Require $storagePage 'x:Name="UsageBar"' "Storage visualizer missing"
Require $storagePage 'x:Name="RowOriginalsFolder"' "Saved clips folder missing"
Require $storagePage 'x:Name="RowExportsFolder"' "Separate export folder missing"
Require $storagePage 'x:Name="BtnAddFolder"' "Linked folders must be managed inline"
Require $storagePage 'x:Name="BtnCancelScan"' "Slow scans must be cancelable"
Require $storagePage 'x:Name="RowStorageCap"' "Storage limit missing"
Require $storagePage 'x:Name="BtnClearPreviews"' "Clear previews missing"
Require $sharingPage 'x:Name="ChkEnableWebhook"' "Optional webhook toggle missing"
Require $generalPage 'x:Name="ChkClipSavedOverlay"' "Independent overlay preference missing"
Require $generalPage 'x:Name="ChkClipSavedSound"' "Independent sound preference missing"
Require $generalPage 'x:Name="BtnCheckUpdates"' "Software updates missing"
Require $aboutPage 'Uninstall Flick' "Uninstall must stay in Settings"
Require $settingsCopy 'Changes apply next time replay starts\.' "Spec copy: the replay-restart note"
Require $settingsCopy 'Oldest clips go to the Recycle Bin\. Favorites are never removed\.' "Spec copy: the storage cap help"

# ---- Toast (spec 5.5) and notifications ----
Require $toastWindow 'Style="\{StaticResource Flick\.Window\}"' "The toast window root must use Flick.Window"
Require $toastWindow 'ShowActivated="False"' "Toasts must never activate"
Require $toastWindow 'ShowInTaskbar="False"' "Toasts must stay out of the taskbar"
Require $toastWindowCode 'WsExNoactivate' "Toasts must set WS_EX_NOACTIVATE"
Require $toast 'Flick\.Image\.BrandMark' "The toast must show the full-squircle logo"
Forbid $toast 'LinearGradientBrush|<Ellipse' "The toast must not add a circular badge or gradient divider"
Require $toast 'x:Name="BtnToastAction"' "Toast primary action missing"
Require $notify 'if \(playSound\) PlayChime\(' "The sound preference must be independent"
Require $notify '_window\.Close\(' "The toast window must be closed, not kept"
Require $notify 'FlickVisualPreferences\.ShouldAnimate' "Toast animation must respect the Windows setting"
Forbid $notify 'clipTitle|Last Round Clutch' "Save notifications must not accept clip titles"
Require $preview 'Style="\{StaticResource Flick\.Window\}"' "The design preview root must use Flick.Window"

# ---- Theme, chrome and accessibility ----
Require $app 'Flick\.Chrome\.xaml' "Global chrome resource dictionary missing"
Require $chrome 'PART_Track' "Native scrollbar Track missing"
Require $chrome 'PageUpCommand' "PageUp behaviour missing"
Require $chrome 'PageDownCommand' "PageDown behaviour missing"
Require $chrome 'TargetType="\{x:Type ContextMenu\}"' "Themed popup menu template missing"
Require $chrome 'TargetType="\{x:Type MenuItem\}"' "Themed menu item missing"
Require $chrome 'IsKeyboardFocusWithin' "Keyboard focus indicator missing"
Require $controls 'VirtualizingStackPanel\.IsVirtualizing' "List virtualization lost"
Require $typography 'Flick\.Image\.BrandMark' "The logo token must persist"
Require $typography '<Setter Property="Stretch" Value="Uniform"' "The logo must not distort"
Require $backdrop 'DwmwaUseImmersiveDarkMode\s*=\s*20' "Dark caption attribute missing"
Require $backdrop 'SystemParameters\.HighContrast' "Windows high contrast must remain OS-owned"
Require $accessibility 'SystemParameters\.HighContrast' "Windows high contrast is not honoured"
Require $accessibility 'SystemParameters\.ClientAreaAnimation' "Reduced motion is not honoured"
Require $accessibility 'EnableTransparency' "The Windows transparency option is ignored"

# ---- Model, storage, media and share invariants carried from Slices 2-5 ----
Require $settingsModel 'ShowClipSavedOverlay\s*\{\s*get;\s*set;\s*\}\s*=\s*true;' "The overlay must be on by default"
Require $settingsModel 'PlayClipSavedSound\s*\{\s*get;\s*set;\s*\}\s*=\s*true;' "The sound must be on by default"
Require $settingsModel 'RequiresExplicitSettingsSave' "Recovered settings must block incidental disk writes"
Require $settingsModel 'SaveReviewedToFile\(' "Reviewed settings must verify the persisted JSON"
Require $vm 'ClipSavedConfirmed\?\.Invoke\(clip\)' "Confirmed clip event missing"
Require $vm 'ReplaySaveFailed\?\.Invoke' "Save failure event missing"
Require $vm 'MatchesSavedPreference' "Startup must restore the source by safe identity"
Require $vm '!Targets\.Contains\(SelectedTarget\)' "Starting capture with a stale source must be refused"
Require $vm 'ClipSourceFilter' "Source filtering must be wired"
Require $vm 'ImportFolderAsync' "Import needs a real async operation"
Require $vm '_importCancellation\?\.Cancel\(\)' "Capture must be able to preempt imports"
Require $vm 'LibraryObservableCollection' "Bulk UI collection updates required"
Require $vm '_audioEditCommitTimer' "Audio writes must be debounced"
Require $vm 'FlushPendingAudioEdits' "Pending audio edits must be saved when changing clips or exiting"
Require $vm 'CancelExport\(' "Export cancel missing"
Require $vm 'EnableDiscordWebhook' "The webhook requires opt-in"
Require $vm 'TryGetReadyShareFile' "Clipboard and webhook files require readiness"
Require $vm 'public bool IsCaptureActive => CaptureActive' "Live capture state must include tests and reservations"
Require $vmAudio 'BuildPlaybackPreviewAsync' "Preview modes must use the real FFmpeg preview"
Require $clipModel 'public bool IsImported' "Imported ownership must be explicit"
Require $clipModel 'public bool IsAvailable' "Offline library metadata must remain visible"
Require $clipModel 'INotifyPropertyChanged' "Audio row values must notify the UI"
Require $storage 'connected_sources\.json' "Linked folders must persist"
Require $storage '_indexReadFailed' "A corrupt clip index must not be overwritten"
Require $storage '_sourcesReadFailed' "A corrupt folder registry must not be overwritten"
Require $storage 'if \(clip\.IsImported\)' "Deleting an imported video must unlink instead"
Require $storage '_ignoredImportedPaths\.Add' "Excluded imports must not return on rescan"
Require $storage '_scanGate\s*=\s*new\(1, 1\)' "Folder scanning must stay bounded"
Require $storage 'DiscoverVideosWithLimits' "Folder scans must use bounded discovery"
Require $paths 'MaximumMediaFilesPerScan\s*=\s*10000' "Folder scans need the 10,000-video safety cap"
Require $paths 'MaximumDirectoryDepth\s*=\s*8' "Folder scans need the eight-level safety cap"
Require $paths 'FileAttributes\.ReparsePoint' "Folder scanning must avoid symlink and junction traversal"
Require $media 'PreviewCache' "Local playback cache missing"
Require $media 'JobObject' "Preview FFmpeg processes must be owned"
Require $previewPolicy 'MaximumSeconds = 180' "Compatibility preview limit missing"
Require $audioDefaults 'ShouldMute' "Source-aware audio defaults missing"
Require $math 'MinSelectionSeconds = 0\.25' "Quarter-second trim safety missing"
Require $validator 'double\.IsFinite' "NaN and infinity validation missing"
Require $targets 'DefaultMb = 20' "The default must be 20 decimal MB"
Require $targets '10, 20, 50, 100' "All standard export presets must exist"
Require $targets 'megabytes \* 1_000_000L' "File limits are decimal bytes, not MiB"
Require $ready 'ExportFingerprint\.Compute' "A ready file must match the selected trim, audio and fingerprint"
Require $ready 'exported\.Length == 0' "An empty file must not be shareable"
Require $naming 'SHA256\.HashData' "Separate imported clips need collision-resistant output names"
Require $exporter 'ShareExportNaming\.ForOriginal' "The exporter must use collision-resistant output names"
Require $shareService 'ExportForDiscordAsync\(' "The real media export must remain"
Require $targetRules 'WindowExecutable' "A saved window identity must not degrade to desktop capture"

# ---- Saved success is linked to validated, registered media ----
$registeredAt = $vm.IndexOf("await _storage.RegisterNewOriginalAsync")
$confirmedAt = $vm.IndexOf("ClipSavedConfirmed?.Invoke")
if ($registeredAt -lt 0 -or $confirmedAt -lt $registeredAt) {
    throw "Flick 1.1 GUI contract FAILED: the success toast is not linked to validated, registered media"
}

# ---- Exactly one preview decoder; no native message boxes; no blur ----
$mediaElements = 0
foreach ($file in $xamlFiles) {
    [xml]$doc = Get-Content -LiteralPath $file.FullName -Raw
    $ns = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $ns.AddNamespace('w', 'http://schemas.microsoft.com/winfx/2006/xaml/presentation')
    $mediaElements += $doc.SelectNodes('//w:MediaElement', $ns).Count
    if ((Get-Content -LiteralPath $file.FullName -Raw) -match '<BlurEffect\b') { throw "WPF BlurEffect is not allowed (lightweight rule): $($file.Name)" }
}
if ($mediaElements -ne 1) { throw "Exactly one preview decoder is permitted; found $mediaElements MediaElement(s)" }
Get-ChildItem -LiteralPath (Join-Path $root "src/LocalClip.App") -Filter '*.cs' -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | ForEach-Object {
        if ((Get-Content -LiteralPath $_.FullName -Raw) -match '\bMessageBox\.Show\(') { throw "Native app-owned message dialog: $($_.Name)" }
    }

# ---- Text contrast measured from the named colour tokens (WCAG 4.5:1) ----
[xml]$theme = Read "src/LocalClip.App/Resources/Theme/Flick.Colors.xaml"
$xmlns = "http://schemas.microsoft.com/winfx/2006/xaml"
$colors = @{}
foreach ($node in $theme.DocumentElement.ChildNodes) {
    if ($node.LocalName -ne "Color") { continue }
    $key = $node.GetAttribute("Key", $xmlns)
    if ($key -and $node.InnerText -match '^#(?:FF)?[0-9A-Fa-f]{6}$') { $colors[$key] = $node.InnerText }
}
function ToLinear([double]$v) {
    if ($v -le 0.04045) { return $v / 12.92 }
    return [Math]::Pow(($v + 0.055) / 1.055, 2.4)
}
function Lum([string]$hex) {
    if ($hex.Length -eq 9) { $hex = "#" + $hex.Substring(3) }
    $r = ToLinear ([Convert]::ToInt32($hex.Substring(1, 2), 16) / 255.0)
    $g = ToLinear ([Convert]::ToInt32($hex.Substring(3, 2), 16) / 255.0)
    $b = ToLinear ([Convert]::ToInt32($hex.Substring(5, 2), 16) / 255.0)
    return 0.2126 * $r + 0.7152 * $g + 0.0722 * $b
}
function Contrast([string]$a, [string]$b) {
    $first = Lum $a
    $second = Lum $b
    if ($first -lt $second) { $swap = $first; $first = $second; $second = $swap }
    return ($first + 0.05) / ($second + 0.05)
}
$pairs = @(
    @("Flick.Color.TextPrimary", "Flick.Color.Canvas"),
    @("Flick.Color.TextPrimary", "Flick.Color.Surface"),
    @("Flick.Color.TextSecondary", "Flick.Color.Surface"),
    @("Flick.Color.TextMuted", "Flick.Color.Raised"),
    @("Flick.Color.OnAccentFill", "Flick.Color.Accent")
)
foreach ($pair in $pairs) {
    $nameA = $pair[0]; $nameB = $pair[1]
    if (!$colors.ContainsKey($nameA) -or !$colors.ContainsKey($nameB)) { throw "Missing a design token: $nameA / $nameB" }
    $ratio = Contrast $colors[$nameA] $colors[$nameB]
    if ($ratio -lt 4.5) { throw "Insufficient text contrast for $nameA against $nameB : $([Math]::Round($ratio,2)):1" }
}

Write-Host "Flick 1.1 GUI source contracts PASS: shell, shelf, editor, Settings, toast, theme and carried invariants; $($pairs.Count) contrast pairs >= 4.5:1." -ForegroundColor Green
Write-Host "Rendering, focus order, DPI, FPS, GPU, gameplay and Discord acceptance are NOT tested here."
