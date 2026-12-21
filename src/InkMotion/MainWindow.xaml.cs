using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Dispatching;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Display;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Foundation;
using WinRT.Interop;

namespace InkMotion;

public sealed partial class MainWindow : Window
{
    private const double FramesPerSecond = 24;
    private const int MaximumHistoryEntries = 100;
    private const string BaseInkLayerId = "ink-1";
    private readonly List<EditorFrame> _frames = [new()];
    private readonly List<InkLayerProject> _inkLayers = [new()];
    private readonly List<InkLayerGroup> _inkLayerGroups = [];
    private readonly HashSet<int> _interpolatedFrameIndices = [];
    private readonly Stack<EditorProject> _undoHistory = [];
    private readonly Stack<EditorProject> _redoHistory = [];
    private readonly List<AudioTrackRuntime> _audioTracks = [];
    private readonly Dictionary<AudioVst3PluginProject, Vst3PluginEditor> _vst3Editors = [];
    private readonly AudioPreviewBus _audioPreviewBus = new();
    private AudioChannelLayout _audioMixLayout = AudioChannelLayout.Stereo;
    private readonly DispatcherQueueTimer _playbackTimer;
    private readonly Stopwatch _timelineClock = new();
    private int _selectedFrameIndex;
    private int _playheadFramePosition;
    private int _selectedAudioTrackIndex = -1;
    private double _frameRate = FramesPerSecond;
    private ProjectCanvasSize? _projectCanvasSize;
    private ProjectColourSettings? _projectColour;
    private DisplayInformation? _hdrDisplayInformation;
    private bool _hdrDisplayActive;
    private string? _hdrPreviewIssue;
    private string _activeInkLayerId = BaseInkLayerId;
    private uint _brushColour = 0xFFFFA500;
    private double _brushWidth = 4;
    private uint? _activePointerId;
    private InkGroupPlacement _pointerGroup = InkGroupPlacement.Identity;
    private List<InkPoint>? _activeStroke;
    private EditorProject? _pendingEdit;
    private bool _pendingEditChanged;
    private StorageFile? _projectFile;
    private bool _isPlaying;
    private bool _isEraser;
    private InkBrushTexture? _inkModifierTool;
    private Point? _lastEraserPoint;
    private InkShape? _inkShape;
    private Point _shapeStartPoint;
    private bool _isRestoringProject;
    private bool _isInitialising = true;
    private string _workspace = "Video";
    private TimeSpan _timelinePosition;
    private TimeSpan _timelineStartPosition;

    public MainWindow()
    {
        InitializeComponent();
        _isInitialising = false;
        Title = "InkMotion";
        ConfigureTitleBar();
        ShowWorkspace("Video");
        _playbackTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _playbackTimer.Interval = TimeSpan.FromMilliseconds(16);
        _playbackTimer.Tick += PlaybackTimer_Tick;
        Closed += MainWindow_Closed;
        AppWindow.Closing += MainWindow_ScreenRecordingClosing;
        InitialiseVideoTimeline();
        InitialiseAudioRecordingControls();
        InitialiseAudioMonitoring();
        _audioPreviewBus.PlaybackStopped += AudioPreviewBus_PlaybackStopped;
        UpdateSelectedAudioTrack();
        RefreshAudioTracks();
        RefreshInkLayers();
        InkBrushPresetSelector.ItemsSource = InkBrushPresets.All.Select(preset => preset.Name).ToArray();
        RefreshTimeline();
        RenderCurrentInk();
        UpdateFrameStatus();
        UpdateExportProfileReadout();
        UpdateAudioExportOptions();
        InitialiseExportJobs();
        InitialiseEditorLayout();
        InitialiseFFmpegPreference();
        InitialiseQuickStartGuide();
        UpdateProjectCanvasControls();
        UpdateProjectColourControls();
        InitialiseHdrPreviewDisplayInformation();
    }

    private EditorFrame CurrentFrame => _frames[_selectedFrameIndex];
    private InkLayerProject CurrentInkLayer => _inkLayers.First(layer => layer.Id == _activeInkLayerId);
    private List<List<InkPoint>> CurrentStrokes => GetLayerStrokes(CurrentFrame, _activeInkLayerId, create: true);

    private List<List<InkPoint>> GetLayerStrokes(EditorFrame frame, string layerId, bool create = false)
    {
        if (layerId == BaseInkLayerId)
        {
            return frame.Strokes;
        }

        if (frame.LayerStrokes.TryGetValue(layerId, out List<List<InkPoint>>? strokes))
        {
            return strokes;
        }

        if (!create)
        {
            return [];
        }

        strokes = [];
        frame.LayerStrokes.Add(layerId, strokes);
        return strokes;
    }

    private IReadOnlyList<List<InkPoint>> GetDisplayedLayerStrokes(int frameIndex, string layerId) =>
        InkAnimation.GetDisplayedStrokes(_frames, frameIndex, frame => GetLayerStrokes(frame, layerId));

    private void AddInkLayer_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        string id = $"ink-{Guid.NewGuid():N}";
        var layer = new InkLayerProject { Id = id, Name = $"Ink {_inkLayers.Count + 1}" };
        _inkLayers.Add(layer);
        _activeInkLayerId = id;
        MarkEditChanged();
        CommitEdit();
        RefreshInkLayers();
        RefreshTimeline();
        RenderCurrentInk();
        UpdateFrameStatus();
        StatusText.Text = $"{layer.Name} added.";
        ObserveQuickStartAction(QuickStartAction.LayerAdded);
    }

    private void RefreshInkLayers(string? selectedGroupId = null)
    {
        _isRestoringProject = true;
        InkLayerSelector.ItemsSource = null;
        InkLayerSelector.ItemsSource = _inkLayers;
        InkLayerSelector.SelectedItem = _inkLayers.FirstOrDefault(layer => layer.Id == _activeInkLayerId);
        RefreshInkLayerGroups(selectedGroupId ?? CurrentInkLayer.GroupId);
        UpdateInkLayerControls();
        _compositeGraphWindow?.Reload();
        _isRestoringProject = false;
    }

    private void UpdateInkLayerControls()
    {
        InkLayerVisibilityButton.IsChecked = CurrentInkLayer.IsVisible;
        InkLayerVisibilityButton.Content = CurrentInkLayer.IsVisible ? "Hide layer" : "Show layer";
        InkLayerLockButton.IsChecked = CurrentInkLayer.IsLocked;
        InkLayerLockButton.Content = CurrentInkLayer.IsLocked ? "Unlock drawing" : "Lock drawing";
        InkAlphaLockToggle.IsChecked = CurrentInkLayer.AlphaLock;
        UpdateLipSyncReadout();
        InkLayerNameBox.Text = CurrentInkLayer.Name;
        if (InkTrackNameText is not null)
        {
            InkTrackNameText.Text = CurrentInkLayer.Name;
        }
        InkLayerOpacitySlider.Value = CurrentInkLayer.Opacity;
        InkLayerOpacitySlider.IsEnabled = CurrentInkLayer.IsVisible && !CurrentInkLayer.IsLocked;
        InkLayerBlendModeSelector.SelectedItem = InkLayerBlendModeSelector.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag?.ToString() == CurrentInkLayer.BlendMode.ToString());
        InkLayerBlendModeSelector.IsEnabled = CurrentInkLayer.IsVisible && !CurrentInkLayer.IsLocked;
        UpdateInkLayerEffectControls();
        UpdateInkTrackingControls();
    }

    private void InkLayer_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringProject || InkLayerSelector.SelectedItem is not InkLayerProject layer)
        {
            return;
        }

        FinishActiveEdit();
        CancelInkTrackingSelection();
        _activeInkLayerId = layer.Id;
        UpdateGroupMembership();
        InkLayerGroupSelector.SelectedIndex = _inkGroupIds.IndexOf(layer.GroupId);
        UpdateInkLayerControls();
        RefreshTimeline();
        RenderCurrentInk();
        UpdateFrameStatus();
    }

    private void InkLayerVisibility_Click(object sender, RoutedEventArgs e)
    {
        bool visible = InkLayerVisibilityButton.IsChecked == true;
        if (!visible && _inkLayers.Count(layer => layer.IsVisible) == 1)
        {
            _isRestoringProject = true;
            InkLayerVisibilityButton.IsChecked = true;
            _isRestoringProject = false;
            StatusText.Text = "At least one ink layer must remain visible.";
            return;
        }

        BeginEdit();
        CurrentInkLayer.IsVisible = visible;
        MarkEditChanged();
        CommitEdit();
        UpdateInkLayerControls();
        RenderCurrentInk();
    }

    private void InkLayerOpacity_Changed(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isRestoringProject || _isInitialising || CurrentInkLayer.IsLocked)
        {
            return;
        }

        BeginEdit();
        CurrentInkLayer.Opacity = e.NewValue;
        MarkEditChanged();
        RenderCurrentInk();
    }

    private void InkLayerOpacity_LostFocus(object sender, RoutedEventArgs e)
    {
        FinishActiveEdit();
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (IsLanSessionActive)
        {
            StatusText.Text = "Leave the collaboration session before opening another project.";
            return;
        }
        if (_compoundContexts.Count > 0 || _switchingCompound)
        {
            StatusText.Text = "Return to the main timeline before opening another project.";
            return;
        }
        if (IsAudioRecordingInProgress || _screenRecorderWindow?.IsRecording == true)
        {
            StatusText.Text = "Stop recording before opening another project.";
            return;
        }

        PausePlayback();
        FinishActiveEdit();
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".inkmotion");
        picker.FileTypeFilter.Add(ProjectPackage.Extension);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        _lanProjectFileOperations++;
        try
        {
            if (file.FileType.Equals(ProjectPackage.Extension, StringComparison.OrdinalIgnoreCase))
            {
                var folderPicker = new FolderPicker();
                folderPicker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(folderPicker, WindowNative.GetWindowHandle(this));
                StorageFolder? folder = await folderPicker.PickSingleFolderAsync();
                if (folder is null) return;
                string packagePath = file.Path;
                string extracted = await Task.Run(() => ProjectPackage.Extract(packagePath, folder.Path));
                file = await StorageFile.GetFileFromPathAsync(extracted);
            }
            EditorProject project = ProjectMediaPaths.Resolve(await FileIO.ReadTextAsync(file), Path.GetDirectoryName(file.Path)!);
            if (IsLanSessionActive)
                throw new InvalidDataException("Leave the collaboration session before opening another project.");
            ClearEditingClipboard();
            ClearHistory();
            RestoreProjectState(project);
            string? audioWarning = await LoadAudioTracksAsync(project.AudioTracks);
            _projectFile = file;
            UnsavedIndicator.Visibility = Visibility.Collapsed;

            string? sourceWarning = await LoadTimelineSourcesAsync();
            StatusText.Text = sourceWarning is null
                ? $"Project opened  ·  {file.Name}"
                : $"Project opened  ·  {sourceWarning}";

            if (audioWarning is not null)
            {
                StatusText.Text += $"  ·  {audioWarning}";
            }
        }
        catch (Exception ex) when (IsProjectFileException(ex))
        {
            StatusText.Text = $"Could not open project: {ex.Message}";
        }
        finally { _lanProjectFileOperations--; }
    }

    private async void SaveProject_Click(object sender, RoutedEventArgs e)
    {
        if (_compoundContexts.Count > 0 || _switchingCompound)
        {
            StatusText.Text = "Return to the main timeline before saving the project.";
            return;
        }
        PausePlayback();
        FinishActiveEdit();
        StorageFile? file = _projectFile;
        if (file is null)
        {
            var picker = new FileSavePicker
            {
                SuggestedFileName = "Untitled.inkmotion",
                DefaultFileExtension = ".inkmotion",
            };
            picker.FileTypeChoices.Add("InkMotion project", [".inkmotion"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }
        }

        _lanProjectFileOperations++;
        try
        {
            await FileIO.WriteTextAsync(file, ProjectMediaPaths.Serialise(CreateProjectSnapshot(), Path.GetDirectoryName(file.Path)!));
            _projectFile = file;
            UnsavedIndicator.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Project saved  ·  {file.Name}";
        }
        catch (Exception ex) when (IsProjectFileException(ex))
        {
            StatusText.Text = $"Could not save project: {ex.Message}";
        }
        finally { _lanProjectFileOperations--; }
    }

    private async void OpenAudio_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        FinishActiveEdit();
        var picker = new FileOpenPicker();
        foreach (string extension in new[] { ".mp3", ".wav", ".m4a", ".aac", ".wma", ".flac" })
        {
            picker.FileTypeFilter.Add(extension);
        }

        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            file = await PrepareMediaImportAsync(file);
            if (file is null) return;
            if (!CanApplyLanBackgroundEdit()) return;
            if (_selectedAudioTrackIndex < 0 || _selectedAudioTrackIndex >= _audioTracks.Count)
            {
                AddAudioTrack();
            }

            AudioTrackRuntime track = _audioTracks[_selectedAudioTrackIndex];
            LoadAudio(track, file);
            if (track.LoadError is string loadError)
            {
                ClearHistory();
                UpdateSelectedAudioTrack();
                RefreshAudioTracks();
                StatusText.Text = $"Could not load audio: {loadError}";
                return;
            }

            await LoadAudioWaveformAsync(track);
            if (!_audioTracks.Contains(track) || !CanApplyLanBackgroundEdit()) return;
            bool tagsLoaded = await LoadAudioTagsAsync(track);
            if (!_audioTracks.Contains(track)) return;
            ClearHistory();
            UpdateSelectedAudioTrack();
            RefreshAudioTracks();
            StatusText.Text = tagsLoaded
                ? $"Loaded audio  ·  {file.Name}"
                : $"Loaded audio, but could not read its tags  ·  {file.Name}";
        }
        catch (Exception ex) when (IsFileAccessException(ex))
        {
            StatusText.Text = $"Could not load audio: {ex.Message}";
        }
    }

    private void Workspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string workspace })
        {
            ShowWorkspace(workspace);
            if (workspace == "Ink") ObserveQuickStartAction(QuickStartAction.InkWorkspaceOpened);
            if (workspace == "Export") ObserveQuickStartAction(QuickStartAction.ExportWorkspaceOpened);
        }
    }

    private void ShowWorkspace(string workspace)
    {
        if (InkSurface is not null && workspace != "Ink") CancelInkTrackingSelection();
        if (_workspace != workspace)
        {
            VideoActionBar.IsOpen = false;
            AudioActionBar.IsOpen = false;
            InkActionBar.IsOpen = false;
            ExportActionBar.IsOpen = false;
        }
        if (_titleGesture is not null)
        {
            FinishActiveEdit();
        }
        _workspace = workspace;
        UpdateHdrPreviewSurfaceVisibility();
        SetPageButtonState(VideoWorkspaceButton, workspace == "Video");
        SetPageButtonState(AudioWorkspaceButton, workspace == "Audio");
        SetPageButtonState(InkWorkspaceButton, workspace == "Ink");
        SetPageButtonState(ExportWorkspaceButton, workspace == "Export");

        bool isVideoWorkspace = workspace == "Video";
        bool isAudioWorkspace = workspace == "Audio";
        bool isInkWorkspace = workspace == "Ink";
        bool isExportWorkspace = workspace == "Export";
        VideoActionBar.Visibility = isVideoWorkspace ? Visibility.Visible : Visibility.Collapsed;
        AudioActionBar.Visibility = isAudioWorkspace ? Visibility.Visible : Visibility.Collapsed;
        InkActionBar.Visibility = isInkWorkspace ? Visibility.Visible : Visibility.Collapsed;
        ExportActionBar.Visibility = isExportWorkspace ? Visibility.Visible : Visibility.Collapsed;
        VideoInspectorPanel.Visibility = isVideoWorkspace ? Visibility.Visible : Visibility.Collapsed;
        AudioInspectorPanel.Visibility = isAudioWorkspace ? Visibility.Visible : Visibility.Collapsed;
        InkInspectorPanel.Visibility = isInkWorkspace ? Visibility.Visible : Visibility.Collapsed;
        ExportInspectorPanel.Visibility = isExportWorkspace ? Visibility.Visible : Visibility.Collapsed;
        VideoTimelineTools.Visibility = isVideoWorkspace || isExportWorkspace ? Visibility.Visible : Visibility.Collapsed;
        VideoTimelineHint.Visibility = isVideoWorkspace || isExportWorkspace ? Visibility.Visible : Visibility.Collapsed;
        InkCelTools.Visibility = isInkWorkspace ? Visibility.Visible : Visibility.Collapsed;
        InkTimelineHint.Visibility = isInkWorkspace ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreviewMode();
        UpdateInkCanvasView();
        WorkspaceStatusText.Text = workspace switch
        {
            "Audio" => "Audio Editor",
            "Ink" => "Ink Editor",
            "Export" => "Export",
            _ => "Video Editor",
        };

        UpdateTitleBarPassthrough();
        ApplyEditorLayout();
        UpdateTrackPlayheads();
        FollowTrackPlayhead();
    }

    private bool IsOriginalPreview => OriginalPreviewToggle?.IsOn == true;

    private void OriginalPreview_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitialising)
        {
            return;
        }

        PausePlayback();
        FinishActiveEdit();
        CancelInkTrackingSelection();
        UpdatePreviewMode();
        SyncVideoPreview(CurrentPlaybackSeconds, forceSeek: true);
        SyncAudioTracks(TimeSpan.FromSeconds(CurrentPlaybackSeconds), startPlayback: false);
        StatusText.Text = IsOriginalPreview
            ? "Original source at the playhead; overlays and added audio are bypassed. Export is unchanged."
            : "Modified timeline preview. Export is unchanged.";
    }

    private void UpdatePreviewMode()
    {
        CompositionSurface.Visibility = IsOriginalPreview ? Visibility.Collapsed : Visibility.Visible;
        UpdateHdrPreviewSurfaceVisibility();
        if (IsOriginalPreview)
        {
            DisposePreviewVideoFrameSources();
            SetVideoScopeUnavailable("Switch to Modified preview to view the active clip's RGB distribution.");
        }
        InkSurface.Visibility = IsOriginalPreview ? Visibility.Collapsed : Visibility.Visible;
        InkSurface.IsHitTestVisible = _workspace == "Ink" && !IsOriginalPreview;
        TitleAdornerSurface.Visibility = _workspace == "Video" && !IsOriginalPreview
            ? Visibility.Visible : Visibility.Collapsed;
        TitleAdornerSurface.Invalidate();
        PreviewCaption.Text = IsOriginalPreview ? "ORIGINAL SOURCE · AT PLAYHEAD" : "MODIFIED";
        RenderCurrentInk();
        CompositionSurface.Invalidate();
    }

    private void UpdatePreviewEmptyState()
    {
        if (IsOriginalPreview)
        {
            EmptyState.Visibility = _previewMediaSource is null ? Visibility.Visible : Visibility.Collapsed;
            EmptyPreviewHeading.Text = "No original video at the playhead";
            EmptyPreviewHint.Text = "Original compares the active video source, not added images, titles, ink or audio.";
        }
        else
        {
            bool hasInk = HasVisibleInkAtPlayhead();
            EmptyState.Visibility = HasTimelineClips || hasInk ? Visibility.Collapsed : Visibility.Visible;
            EmptyPreviewHeading.Text = _workspace == "Audio" ? "Audio and video preview" : "Your canvas is ready";
            EmptyPreviewHint.Text = _workspace == "Audio"
                ? "Add audio to the tracks below. Add video to see it alongside your mix."
                : "Add a video, image or title, then draw in Ink Editor.";
        }
    }

    private bool HasVisibleInkAtPlayhead()
    {
        if (InkCompositeGraphs.HasProceduralContent(_compositeGraph)) return true;
        int frameIndex = InkTimeline.GetFrameIndexAtPosition(_frames, _playheadFramePosition);
        double seconds = _playheadFramePosition / _frameRate;
        var inkProject = new EditorProject { Frames = _frames, FrameRate = _frameRate,
            CharacterRig = _characterRig, AudioTracks = _audioTracks.Select(track => track.Project).ToList() };
        var layout = InkGroupLayout.Resolve(_inkLayerGroups);
        if (_inkLayers.Any(layer => layout.IsVisible(layer) &&
            InkObjectMotion.IsVisible(layer.ObjectTracking, seconds) &&
            InkObjectMotion.IsSourceCurrent(layer.ObjectTracking, _videoTracks) &&
            InkCharacterRigs.Strokes(inkProject, frameIndex, layer, seconds,
                (float)Math.Max(1, InkSurface.ActualWidth), (float)Math.Max(1, InkSurface.ActualHeight)).Any(stroke => stroke.Count > 0)))
        {
            return true;
        }

        return _frames[frameIndex].TextOverlays.Any(overlay =>
            InkObjectMotion.IsVisible(overlay.ObjectTracking, seconds) &&
            InkObjectMotion.IsSourceCurrent(overlay.ObjectTracking, _videoTracks));
    }

    private static void SetPageButtonState(Button button, bool selected)
    {
        button.Background = selected
            ? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Foreground = (Brush)Application.Current.Resources[
            selected ? "TextOnAccentFillColorPrimaryBrush" : "TextSecondaryBrush"];
    }

    private void LoadAudio(AudioTrackRuntime track, StorageFile file)
    {
        ClearAudioMasterAnalysis();
        PausePlayback();
        track.Project.AudioPath = file.Path;
        track.Project.StartFrame = _playheadFramePosition + 1;
        track.Project.SourceInSeconds = 0;
        track.Project.SourceOutSeconds = null;
        track.Project.FadeInSeconds = 0;
        track.Project.FadeOutSeconds = 0;
        track.Project.GainDecibels = 0;
        track.WaveformPeaks = [];
        OpenAudioPlayer(track);
        AudioVolumeSlider.Value = track.Project.Volume;
        AudioMuteButton.IsChecked = track.Project.Muted;
        UnsavedIndicator.Visibility = Visibility.Visible;
    }

    private void AudioTag_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isRestoringProject ||
            _selectedAudioTrackIndex < 0 ||
            _selectedAudioTrackIndex >= _audioTracks.Count)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(AudioYearBox.Text) &&
            (!uint.TryParse(AudioYearBox.Text, out uint year) || year > 9999))
        {
            StatusText.Text = "Audio tag year must be between 1 and 9999.";
            return;
        }

        AudioTrackProject project = _audioTracks[_selectedAudioTrackIndex].Project;
        uint parsedYear = uint.TryParse(AudioYearBox.Text, out uint parsed) ? parsed : 0;
        if (project.Title == AudioTitleBox.Text &&
            project.Artist == AudioArtistBox.Text &&
            project.Album == AudioAlbumBox.Text &&
            project.Genre == AudioGenreBox.Text &&
            project.Year == parsedYear &&
            project.Comments == AudioCommentsBox.Text)
        {
            return;
        }

        BeginEdit();
        project.Title = AudioTitleBox.Text;
        project.Artist = AudioArtistBox.Text;
        project.Album = AudioAlbumBox.Text;
        project.Genre = AudioGenreBox.Text;
        project.Year = parsedYear;
        project.Comments = AudioCommentsBox.Text;
        project.TagsInitialised = true;
        MarkEditChanged();
        StatusText.Text = "Audio tags edited in the project. Write tags to the audio file to update its metadata.";
    }

    private void AudioTag_LostFocus(object sender, RoutedEventArgs e)
    {
        FinishActiveEdit();
    }

    private async void WriteAudioTags_Click(object sender, RoutedEventArgs e)
    {
        if (IsLanSessionActive)
        {
            StatusText.Text = "Leave collaboration before writing tags to a linked source file.";
            return;
        }
        FinishActiveEdit();
        if (_selectedAudioTrackIndex < 0 || _selectedAudioTrackIndex >= _audioTracks.Count)
        {
            return;
        }

        AudioTrackProject project = _audioTracks[_selectedAudioTrackIndex].Project;
        if (string.IsNullOrWhiteSpace(project.AudioPath) || !File.Exists(project.AudioPath))
        {
            StatusText.Text = "The audio file is unavailable. Relink it before writing tags.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(AudioYearBox.Text) &&
            (!uint.TryParse(AudioYearBox.Text, out uint year) || year > 9999))
        {
            StatusText.Text = "Audio tag year must be between 1 and 9999.";
            return;
        }

        _lanProjectFileOperations++;
        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(project.AudioPath!);
            Windows.Storage.FileProperties.MusicProperties music =
                await file.Properties.GetMusicPropertiesAsync();
            if (IsLanSessionActive)
            {
                StatusText.Text = "Leave collaboration before writing tags to a linked source file.";
                return;
            }
            music.Title = project.Title;
            music.Artist = project.Artist;
            music.Album = project.Album;
            music.Genre.Clear();
            foreach (string genre in project.Genre.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                music.Genre.Add(genre);
            }

            music.Year = project.Year;
            await music.SavePropertiesAsync();
            StatusText.Text = "Audio tags written to the source file. Comments remain stored in the project.";
        }
        catch (Exception ex) when (IsFileAccessException(ex))
        {
            StatusText.Text = $"Could not write audio tags: {ex.Message}";
        }
        finally { _lanProjectFileOperations--; }
    }

    private async Task<bool> LoadAudioTagsAsync(AudioTrackRuntime track)
    {
        if (HasAudioTags(track.Project))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(track.Project.AudioPath) || !track.HasSource)
        {
            return false;
        }

        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(track.Project.AudioPath);
            Windows.Storage.FileProperties.MusicProperties music =
                await file.Properties.GetMusicPropertiesAsync();
            if (!_audioTracks.Contains(track) || !CanApplyLanBackgroundEdit()) return false;
            track.Project.Title = music.Title ?? string.Empty;
            track.Project.Artist = music.Artist ?? string.Empty;
            track.Project.Album = music.Album ?? string.Empty;
            track.Project.Genre = string.Join("; ", music.Genre);
            track.Project.Year = music.Year;
            track.Project.TagsInitialised = true;
            if (_selectedAudioTrackIndex >= 0 &&
                _selectedAudioTrackIndex < _audioTracks.Count &&
                ReferenceEquals(_audioTracks[_selectedAudioTrackIndex], track))
            {
                UpdateSelectedAudioTrack();
            }

            return true;
        }
        catch (Exception ex) when (IsFileAccessException(ex))
        {
            track.LoadError ??= "audio tags could not be read";
            return false;
        }
    }

    private void AddAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        AddAudioTrack();
        ClearHistory();
        UnsavedIndicator.Visibility = Visibility.Visible;
        StatusText.Text = $"Audio track {_selectedAudioTrackIndex + 1} added.";
    }

    private void AddAudioTrack(bool select = true)
    {
        var track = new AudioTrackRuntime(new AudioTrackProject
        {
            StartFrame = _playheadFramePosition + 1,
        });
        _audioTracks.Add(track);
        if (select)
        {
            _selectedAudioTrackIndex = _audioTracks.Count - 1;
            UpdateSelectedAudioTrack();
        }

        RefreshAudioTracks();
    }

    private void SelectAudioTrack(int index)
    {
        if (index < 0 || index >= _audioTracks.Count)
        {
            return;
        }

        _selectedAudioTrackIndex = index;
        UpdateSelectedAudioTrack();
        RefreshAudioTracks();
    }

    private void UpdateSelectedAudioTrack()
    {
        UpdateAudioBusControls();
        UpdateAudioSourceRangeInspector();
        UpdateAudioVideoLinkControls();
        bool hasSelection = _selectedAudioTrackIndex >= 0 && _selectedAudioTrackIndex < _audioTracks.Count;
        bool hasClip = hasSelection && _audioTracks[_selectedAudioTrackIndex].HasSource;
        RelinkMatchingAudioSourcesButton.IsEnabled = hasSelection &&
            !string.IsNullOrWhiteSpace(_audioTracks[_selectedAudioTrackIndex].Project.AudioPath);
        bool hasMonoClip = hasClip && _audioTracks[_selectedAudioTrackIndex].Player is AudioClipPlayer { ChannelCount: 1 };
        UpdateAudioRangeSelection();
        AudioVolumeSlider.IsEnabled = hasSelection;
        AudioMuteButton.IsEnabled = hasSelection;
        AudioSoloButton.IsEnabled = hasClip;
        AudioBalanceBox.IsEnabled = hasClip && _audioMixLayout != AudioChannelLayout.Mono &&
            !(hasMonoClip && _audioTracks[_selectedAudioTrackIndex].Project.SpatialPanEnabled);
        AudioSpatialPanToggle.IsEnabled = hasMonoClip && _audioMixLayout != AudioChannelLayout.Mono;
        AudioSpatialPanAzimuthBox.IsEnabled = AudioSpatialPanToggle.IsEnabled &&
            hasSelection && _audioTracks[_selectedAudioTrackIndex].Project.SpatialPanEnabled;
        MoveAudioClipButton.IsEnabled = hasClip;
        TrimAudioStartButton.IsEnabled = hasClip;
        TrimAudioEndButton.IsEnabled = hasClip;
        SplitAudioButton.IsEnabled = hasClip;
        RemoveAudioClipButton.IsEnabled = hasSelection;
        AudioFadeInBox.IsEnabled = hasClip;
        AudioFadeOutBox.IsEnabled = hasClip;
        AudioTempoBox.IsEnabled = hasClip;
        AudioPitchBox.IsEnabled = hasClip;
        ResetAudioTempoPitchButton.IsEnabled = hasClip;
        NormaliseAudioButton.IsEnabled = hasClip;
        ResetAudioGainButton.IsEnabled = hasClip;
        if (!hasSelection)
        {
            _isRestoringProject = true;
            UpdateAudioEffectsInspector(null);
            AudioTrackLabel.Text = "No audio track selected";
            AudioClipRangeText.Text = "No clip selected";
            AudioGainText.Text = "Clip gain: 0.0 dB";
            AudioFadeInBox.Value = 0;
            AudioFadeOutBox.Value = 0;
            AudioTempoBox.Value = 100;
            AudioPitchBox.Value = 0;
            AudioVolumeSlider.Value = 1;
            AudioMuteButton.IsChecked = false;
            AudioSoloButton.IsChecked = false;
            AudioBalanceBox.Value = 0;
            AudioSpatialPanToggle.IsOn = false;
            AudioSpatialPanAzimuthBox.Value = 0;
            AudioTitleBox.Text = string.Empty;
            AudioArtistBox.Text = string.Empty;
            AudioAlbumBox.Text = string.Empty;
            AudioGenreBox.Text = string.Empty;
            AudioYearBox.Text = string.Empty;
            AudioCommentsBox.Text = string.Empty;
            WriteAudioTagsButton.IsEnabled = false;
            _isRestoringProject = false;
            return;
        }

        AudioTrackRuntime track = _audioTracks[_selectedAudioTrackIndex];
        _isRestoringProject = true;
        UpdateAudioEffectsInspector(hasClip ? track.Project : null);
        AudioTrackLabel.Text = string.IsNullOrWhiteSpace(track.Project.AudioPath)
            ? $"Audio track {_selectedAudioTrackIndex + 1} — empty"
            : $"{System.IO.Path.GetFileName(track.Project.AudioPath)} · starts at frame {track.Project.StartFrame}" +
              (track.Project.LinkedVideoClipId is string linkedId &&
                  VideoTimelineEditing.FindClip(_videoTracks, linkedId) is { } linkedVideo
                  ? $" · linked to {GetClipLabel(linkedVideo.Track, linkedVideo.Clip)}"
                  : string.Empty);
        AudioVolumeSlider.Value = track.Project.Volume;
        AudioMuteButton.IsChecked = track.Project.Muted;
        AudioSoloButton.IsChecked = track.Project.Solo;
        AudioBalanceBox.Value = track.Project.Balance * 100;
        AudioSpatialPanToggle.IsOn = track.Project.SpatialPanEnabled;
        AudioSpatialPanAzimuthBox.Value = track.Project.SpatialPanAzimuthDegrees;
        AudioFadeInBox.Value = track.Project.FadeInSeconds;
        AudioFadeOutBox.Value = track.Project.FadeOutSeconds;
        AudioTempoBox.Value = track.Project.TempoPercent;
        AudioPitchBox.Value = track.Project.PitchSemitones;
        AudioGainText.Text = $"Clip gain: {track.Project.GainDecibels:+0.0;-0.0;0.0} dB";
        AudioClipRangeText.Text = track.Player is AudioClipPlayer player
            ? $"Source {FormatSeconds(track.Project.SourceInSeconds)} – " +
              $"{FormatSeconds(AudioClipEditing.GetClipEnd(track.Project.SourceInSeconds, track.Project.SourceOutSeconds, player.DurationSeconds))}" +
              $" · {FormatSeconds(AudioClipEditing.GetTimelineDuration(track.Project, player.DurationSeconds))} on the timeline" +
              $" · {player.ChannelCount} channel{(player.ChannelCount == 1 ? string.Empty : "s")} ({AudioChannelLayouts.DescribeSource(player.ChannelCount)})" +
              $" mixed to {AudioChannelLayouts.Get(_audioMixLayout).DisplayName}"
            : track.LoadError ?? "No clip on this track";
        AudioTitleBox.Text = track.Project.Title;
        AudioArtistBox.Text = track.Project.Artist;
        AudioAlbumBox.Text = track.Project.Album;
        AudioGenreBox.Text = track.Project.Genre;
        AudioYearBox.Text = track.Project.Year == 0 ? string.Empty : track.Project.Year.ToString();
        AudioCommentsBox.Text = track.Project.Comments;
        WriteAudioTagsButton.IsEnabled = track.HasSource;
        _isRestoringProject = false;
    }

    private void MoveAudioClipToPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAudioTrackIndex < 0 ||
            _selectedAudioTrackIndex >= _audioTracks.Count ||
            !_audioTracks[_selectedAudioTrackIndex].HasSource)
        {
            return;
        }

        AudioTrackRuntime track = _audioTracks[_selectedAudioTrackIndex];
        int playheadFrameNumber = _playheadFramePosition + 1;
        if (track.Project.StartFrame == playheadFrameNumber)
        {
            StatusText.Text = "The audio clip already starts at the playhead.";
            return;
        }

        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        bool moved = LinkedAudioVideoEditing.TryMoveAudio(track.Project, playheadFrameNumber, _videoTracks, _frameRate);
        if (moved)
        {
            MarkEditChanged();
        }

        CommitEdit();
        if (!moved)
        {
            StatusText.Text = "The linked video clip cannot move to the matching timeline position.";
            return;
        }

        SyncAudioTracks(TimeSpan.FromSeconds(_playheadFramePosition / _frameRate), startPlayback: false);
        UpdateSelectedAudioTrack();
        UpdateVideoInspector();
        RefreshAudioTracks();
        RefreshVideoTimeline();
        SeekToCurrentFrame();
        StatusText.Text = track.Project.LinkedVideoClipId is null
            ? $"Audio clip moved to frame {playheadFrameNumber}."
            : $"Linked audio and video moved together to frame {playheadFrameNumber}.";
    }

    private bool TryGetSelectedAudioClip([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AudioTrackRuntime? track)
    {
        track = _selectedAudioTrackIndex >= 0 && _selectedAudioTrackIndex < _audioTracks.Count
            ? _audioTracks[_selectedAudioTrackIndex]
            : null;
        return track?.HasSource == true;
    }

    private void ApplyAudioClipEdit(Func<AudioTrackRuntime, bool> edit, string successMessage, string failureMessage)
    {
        if (!TryGetSelectedAudioClip(out AudioTrackRuntime? track))
        {
            return;
        }

        ApplyAudioTrackEdit(track, edit, successMessage, failureMessage);
    }

    private void ApplyAudioTrackEdit(
        AudioTrackRuntime track,
        Func<AudioTrackRuntime, bool> edit,
        string successMessage,
        string failureMessage)
    {
        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        if (edit(track))
        {
            MarkEditChanged();
            StatusText.Text = successMessage;
        }
        else
        {
            StatusText.Text = failureMessage;
        }

        CommitEdit();
        UpdateAudioTrackPlayers(track);
        SyncAudioTracks(TimeSpan.FromSeconds(_playheadFramePosition / _frameRate), startPlayback: false);
        UpdateSelectedAudioTrack();
        RefreshAudioTracks();
    }

    private void TrimAudioStart_Click(object sender, RoutedEventArgs e) =>
        ApplyAudioClipEdit(
            track => AudioClipEditing.TryTrimStart(track.Project, _playheadFramePosition + 1, _frameRate, track.SourceDurationSeconds),
            $"Audio clip start trimmed to frame {_playheadFramePosition + 1}.",
            "Move the playhead inside the audio clip to trim its start.");

    private void TrimAudioEnd_Click(object sender, RoutedEventArgs e) =>
        ApplyAudioClipEdit(
            track => AudioClipEditing.TryTrimEnd(track.Project, _playheadFramePosition + 1, _frameRate, track.SourceDurationSeconds),
            $"Audio clip end trimmed at frame {_playheadFramePosition + 1}.",
            "Move the playhead inside the audio clip to trim its end.");

    private void SplitAudio_Click(object sender, RoutedEventArgs e) =>
        ApplyAudioClipEdit(
            track =>
            {
                AudioTrackProject? right = AudioClipEditing.Split(
                    track.Project,
                    _playheadFramePosition + 1,
                    _frameRate,
                    track.SourceDurationSeconds);
                if (right is null)
                {
                    return false;
                }

                var runtime = new AudioTrackRuntime(right) { WaveformPeaks = track.WaveformPeaks };
                OpenAudioPlayer(runtime);
                _audioTracks.Insert(_selectedAudioTrackIndex + 1, runtime);
                return true;
            },
            $"Audio clip split at frame {_playheadFramePosition + 1}; the second part is on the next track.",
            "Move the playhead inside the audio clip to split it.");

    private void AudioFade_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isInitialising || _isRestoringProject || !TryGetSelectedAudioClip(out AudioTrackRuntime? track))
        {
            return;
        }

        double seconds = double.IsFinite(args.NewValue) ? args.NewValue : 0;
        bool isFadeIn = ReferenceEquals(sender, AudioFadeInBox);
        double current = isFadeIn ? track.Project.FadeInSeconds : track.Project.FadeOutSeconds;
        if (Math.Abs(current - seconds) < 0.0001)
        {
            return;
        }

        ApplyAudioClipEdit(
            clip =>
            {
                if (isFadeIn)
                {
                    clip.Project.FadeInSeconds = seconds;
                }
                else
                {
                    clip.Project.FadeOutSeconds = seconds;
                }

                AudioClipEditing.ClampFades(clip.Project, clip.SourceDurationSeconds);
                return true;
            },
            isFadeIn ? $"Fade in set to {seconds:0.0#} s." : $"Fade out set to {seconds:0.0#} s.",
            string.Empty);
    }

    private async void NormaliseAudio_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedAudioClip(out AudioTrackRuntime? track) || track.Project.AudioPath is not string path)
        {
            return;
        }

        double start = track.Project.SourceInSeconds;
        double end = AudioClipEditing.GetClipEnd(start, track.Project.SourceOutSeconds, track.SourceDurationSeconds);
        NormaliseAudioButton.IsEnabled = false;
        StatusText.Text = "Analysing clip peak level…";
        float peak;
        try
        {
            peak = await Task.Run(() => AudioWaveformReader.ReadPeak(path, start, end));
        }
        catch (Exception ex) when (
            IsFileAccessException(ex) ||
            ex is InvalidDataException or NotSupportedException or InvalidOperationException or NAudio.MmException)
        {
            StatusText.Text = $"Could not analyse the clip: {ex.Message}";
            UpdateSelectedAudioTrack();
            return;
        }

        if (!CanApplyLanBackgroundEdit() || !_audioTracks.Contains(track) || _audioTracks.IndexOf(track) != _selectedAudioTrackIndex)
        {
            UpdateSelectedAudioTrack();
            return;
        }

        if (peak <= 0)
        {
            StatusText.Text = "The clip is silent, so it cannot be normalised.";
            UpdateSelectedAudioTrack();
            return;
        }

        double gain = AudioClipEditing.CalculateNormalisationGain(peak);
        ApplyAudioClipEdit(
            clip =>
            {
                clip.Project.GainDecibels = gain;
                return true;
            },
            $"Clip normalised to {AudioClipEditing.NormalisationTargetDecibels:0} dBFS ({gain:+0.0;-0.0;0.0} dB).",
            string.Empty);
    }

    private void ResetAudioGain_Click(object sender, RoutedEventArgs e) =>
        ApplyAudioClipEdit(
            track =>
            {
                if (track.Project.GainDecibels == 0)
                {
                    return false;
                }

                track.Project.GainDecibels = 0;
                return true;
            },
            "Clip gain reset to 0 dB.",
            "Clip gain is already 0 dB.");

    private void AudioTempoPitch_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isInitialising || _isRestoringProject || !TryGetSelectedAudioClip(out AudioTrackRuntime? track))
        {
            return;
        }

        bool isTempo = ReferenceEquals(sender, AudioTempoBox);
        double value = double.IsFinite(args.NewValue) ? args.NewValue : isTempo ? 100 : 0;
        value = isTempo
            ? Math.Clamp(value, AudioClipEditing.MinimumTempoPercent, AudioClipEditing.MaximumTempoPercent)
            : Math.Clamp(Math.Round(value * 10) / 10, AudioClipEditing.MinimumPitchSemitones, AudioClipEditing.MaximumPitchSemitones);
        double current = isTempo ? track.Project.TempoPercent : track.Project.PitchSemitones;
        if (Math.Abs(current - value) < 0.0001)
        {
            if (!double.IsFinite(args.NewValue) || Math.Abs(args.NewValue - value) > 0.0001)
            {
                UpdateSelectedAudioTrack();
            }

            return;
        }

        ApplyAudioClipEdit(
            clip =>
            {
                if (isTempo)
                {
                    clip.Project.TempoPercent = value;
                    AudioClipEditing.ClampFades(clip.Project, clip.SourceDurationSeconds);
                }
                else
                {
                    clip.Project.PitchSemitones = value;
                }

                return true;
            },
            isTempo ? $"Tempo set to {value:0.#}% without changing pitch." : $"Pitch set to {value:+0.#;-0.#;0} semitones without changing tempo.",
            string.Empty);
    }

    private void ResetAudioTempoPitch_Click(object sender, RoutedEventArgs e) =>
        ApplyAudioClipEdit(
            track =>
            {
                if (track.Project.TempoPercent == 100 && track.Project.PitchSemitones == 0)
                {
                    return false;
                }

                track.Project.TempoPercent = 100;
                track.Project.PitchSemitones = 0;
                AudioClipEditing.ClampFades(track.Project, track.SourceDurationSeconds);
                return true;
            },
            "Tempo and pitch reset.",
            "Tempo and pitch are already at their original values.");

    private void AudioMixLayout_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitialising || _isRestoringProject ||
            AudioMixLayoutSelector.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !Enum.TryParse(tag, out AudioChannelLayout layout) ||
            layout == _audioMixLayout)
        {
            return;
        }

        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        _audioMixLayout = layout;
        MarkEditChanged();
        CommitEdit();
        foreach (AudioTrackRuntime track in _audioTracks)
        {
            UpdateAudioTrackPlayers(track);
        }

        SyncPreviewSubmixes();
        UpdateAudioMixLayoutSelector();
        UpdateSelectedAudioTrack();
        StatusText.Text = $"Project mix layout set to {AudioChannelLayouts.Get(layout).DisplayName}. Monitoring folds it down to stereo.";
    }

    private void UpdateAudioMixLayoutSelector()
    {
        bool wasRestoringProject = _isRestoringProject;
        _isRestoringProject = true;
        AudioMixLayoutSelector.SelectedItem = AudioMixLayoutSelector.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag as string == _audioMixLayout.ToString());
        _isRestoringProject = wasRestoringProject;
        AudioChannelLayoutInfo info = AudioChannelLayouts.Get(_audioMixLayout);
        AudioMixLayoutText.Text =
            $"{info.ChannelCount} channel{(info.ChannelCount == 1 ? string.Empty : "s")} · " +
            string.Join(" ", info.Speakers.Select(SpeakerAbbreviation)) +
            (info.ChannelCount > 2 ? " · monitored as a stereo fold-down" : string.Empty);
    }

    private static string SpeakerAbbreviation(AudioSpeaker speaker) => speaker switch
    {
        AudioSpeaker.FrontLeft => "L",
        AudioSpeaker.FrontRight => "R",
        AudioSpeaker.FrontCentre => "C",
        AudioSpeaker.LowFrequency => "LFE",
        AudioSpeaker.BackLeft => "Lb",
        AudioSpeaker.BackRight => "Rb",
        AudioSpeaker.BackCentre => "Cb",
        AudioSpeaker.SideLeft => "Ls",
        AudioSpeaker.SideRight => "Rs",
        AudioSpeaker.TopFrontLeft => "Ltf",
        AudioSpeaker.TopFrontRight => "Rtf",
        AudioSpeaker.TopBackLeft => "Ltb",
        AudioSpeaker.TopBackRight => "Rtb",
        _ => speaker.ToString(),
    };

    private static string FormatSeconds(double seconds) =>
        double.IsFinite(seconds) ? TimeSpan.FromSeconds(seconds).ToString(@"m\:ss\.ff") : "end";

    private void RefreshAudioTracks()
    {
        AudioTracksPanel.Children.Clear();
        AudioTrackNamesPanel.Children.Clear();
        if (_audioTracks.Count == 0)
        {
            EnsureDefaultAudioTrack();
        }

        for (int i = 0; i < _audioTracks.Count; i++)
        {
            AudioTrackRuntime track = _audioTracks[i];
            FrameworkElement header = CreateAudioTrackName($"A{i + 1}  Audio", i == _selectedAudioTrackIndex, i);
            header.ContextFlyout = CreateAudioPropertiesMenu(track);
            AudioTrackNamesPanel.Children.Add(header);
            AudioTracksPanel.Children.Add(CreateAudioTrackLane(track, i));
        }
        UpdateProjectMediaBin();
        InvalidateVideoTimeline();
    }

    private void EnsureDefaultAudioTrack()
    {
        if (_audioTracks.Count == 0)
        {
            _audioTracks.Add(new AudioTrackRuntime(new AudioTrackProject()));
        }

        if (_selectedAudioTrackIndex < 0 || _selectedAudioTrackIndex >= _audioTracks.Count)
        {
            _selectedAudioTrackIndex = 0;
        }
        UpdateSelectedAudioTrack();
    }

    private Grid CreateAudioTrackLane(AudioTrackRuntime track, int index)
    {
        var lane = new Grid
        {
            Height = TimelineLaneHeight,
            Margin = new Thickness(0, 0, 6, TimelineLaneSpacing),
            Background = new SolidColorBrush(index == _selectedAudioTrackIndex
                ? Windows.UI.Color.FromArgb(255, 0x23, 0x2A, 0x35)
                : Windows.UI.Color.FromArgb(255, 0x1C, 0x20, 0x28)),
            Tag = index,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(lane, $"Audio track {index + 1}");
        lane.Tapped += (_, _) => SelectAudioTrack(index);

        if (!string.IsNullOrWhiteSpace(track.Project.AudioPath))
        {
            var waveform = new CanvasVirtualControl
            {
                ClearColor = Windows.UI.Color.FromArgb(0, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Tag = track,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(waveform, $"Waveform for audio track {index + 1}");
            waveform.RegionsInvalidated += AudioWaveform_RegionsInvalidated;
            waveform.PointerPressed += AudioWaveform_PointerPressed;
            waveform.PointerMoved += AudioWaveform_PointerMoved;
            waveform.PointerReleased += AudioWaveform_PointerReleased;
            waveform.PointerCaptureLost += AudioWaveform_PointerCaptureLost;

            var content = new Grid();
            content.Children.Add(waveform);
            content.Children.Add(new Border
            {
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Microsoft.UI.Colors.DarkSlateGray),
                Padding = new Thickness(6, 2, 6, 2),
                Child = new TextBlock
                {
                    Text = AudioWaveformLabel(track),
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            });

            var clip = new Button
            {
                Height = TimelineLaneHeight,
                HorizontalAlignment = HorizontalAlignment.Left,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                MinWidth = 0,
                Background = new SolidColorBrush(index == _selectedAudioTrackIndex
                    ? Microsoft.UI.Colors.DarkSlateBlue
                    : Microsoft.UI.Colors.DarkSlateGray),
                Content = content,
                Tag = index,
                ContextFlyout = CreateAudioPropertiesMenu(track),
            };
            clip.Click += AudioTrack_Click;
            lane.Children.Add(clip);
        }
        else
        {
            lane.Children.Add(new TextBlock
            {
                Text = track.LoadError is null ? "Empty audio track · File > Add audio clip…" : track.LoadError,
                Margin = new Thickness(8, 0, 0, 0),
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x6E, 0x76, 0x86)),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            });
        }

        return lane;
    }

    private static string AudioWaveformLabel(AudioTrackRuntime track)
    {
        if (track.WaveformError is not null)
        {
            return track.WaveformError;
        }

        if (track.WaveformLoading)
        {
            return "Generating waveform…";
        }

        return string.IsNullOrWhiteSpace(track.Project.AudioPath)
            ? "Empty audio track"
            : $"{System.IO.Path.GetFileName(track.Project.AudioPath)}  ·  F{track.Project.StartFrame:000}";
    }

    private void AudioWaveform_RegionsInvalidated(CanvasVirtualControl sender, CanvasRegionsInvalidatedEventArgs args)
    {
        if (sender.Tag is not AudioTrackRuntime track)
        {
            return;
        }

        foreach (Windows.Foundation.Rect region in args.InvalidatedRegions)
        {
            using CanvasDrawingSession session = sender.CreateDrawingSession(region);
            DrawAudioWaveform(track, session, (float)sender.ActualWidth, (float)sender.ActualHeight);
        }
    }

    private void DrawAudioWaveform(AudioTrackRuntime track, CanvasDrawingSession session, float width, float height)
    {
        if (track.WaveformPeaks.Length == 0)
        {
            return;
        }

        float centre = height / 2;
        float halfHeight = centre * 0.82f;
        double sourceDuration = track.SourceDurationSeconds;
        int firstPeak = 0;
        int lastPeak = track.WaveformPeaks.Length;
        double clipDuration = AudioClipEditing.GetClipDuration(track.Project, sourceDuration);
        if (sourceDuration > 0)
        {
            double clipEnd = track.Project.SourceInSeconds + clipDuration;
            firstPeak = Math.Clamp((int)Math.Floor(track.Project.SourceInSeconds / sourceDuration * lastPeak), 0, lastPeak - 1);
            lastPeak = Math.Clamp((int)Math.Ceiling(clipEnd / sourceDuration * lastPeak), firstPeak + 1, lastPeak);
        }

        int visiblePeaks = lastPeak - firstPeak;
        float columnWidth = width / visiblePeaks;
        float gain = (float)Math.Clamp(AudioClipEditing.DecibelsToLinear(track.Project.GainDecibels), 0, 4);
        Windows.UI.Color colour = ToColour(0xFF64C8FF);
        for (int i = 0; i < visiblePeaks; i++)
        {
            float amplitude = Math.Min(1, track.WaveformPeaks[firstPeak + i] * gain) * halfHeight;
            if (amplitude <= 0)
            {
                continue;
            }

            float x = (i + 0.5f) * columnWidth;
            session.DrawLine(
                x,
                centre - amplitude,
                x,
                centre + amplitude,
                colour,
                Math.Max(1, columnWidth * 0.7f));
        }

        clipDuration = AudioClipEditing.GetTimelineDuration(track.Project, sourceDuration);
        if (clipDuration <= 0 || !double.IsFinite(clipDuration))
        {
            return;
        }

        Windows.UI.Color fadeColour = ToColour(0xFFFFC857);
        float top = 2;
        float bottom = height - 2;
        if (track.Project.FadeInSeconds > 0)
        {
            float fadeEnd = (float)(track.Project.FadeInSeconds / clipDuration) * width;
            session.DrawLine(0, bottom, fadeEnd, top, fadeColour, 1.5f);
        }

        if (track.Project.FadeOutSeconds > 0)
        {
            float fadeStart = width - (float)(track.Project.FadeOutSeconds / clipDuration) * width;
            session.DrawLine(fadeStart, top, width, bottom, fadeColour, 1.5f);
        }

        if (ReferenceEquals(track, _audioRangeTrack))
        {
            double selectionStart;
            double selectionEnd;
            if (AudioWaveformSampleSelectionToggle.IsOn && track.Player is AudioClipPlayer player &&
                double.IsFinite(AudioSourceFirstSampleBox.Value) && double.IsFinite(AudioSourceEndSampleBox.Value))
            {
                double visibleStart = Math.Round(track.Project.SourceInSeconds * player.SourceSampleRate);
                double visibleEnd = track.Project.SourceOutSeconds is double sourceOut
                    ? Math.Round(sourceOut * player.SourceSampleRate)
                    : player.SourceSampleFrames;
                double visibleLength = visibleEnd - visibleStart;
                selectionStart = visibleLength > 0
                    ? (AudioSourceFirstSampleBox.Value - visibleStart) / visibleLength
                    : 0;
                selectionEnd = visibleLength > 0
                    ? (AudioSourceEndSampleBox.Value - visibleStart) / visibleLength
                    : 0;
            }
            else
            {
                double frameLength = clipDuration * _frameRate;
                selectionStart = (AudioRangeStartBox.Value - track.Project.StartFrame) / frameLength;
                selectionEnd = (AudioRangeEndBox.Value - track.Project.StartFrame) / frameLength;
            }

            float x0 = (float)Math.Clamp(selectionStart, 0, 1) * width;
            float x1 = (float)Math.Clamp(selectionEnd, 0, 1) * width;
            if (x1 > x0)
            {
                session.FillRectangle(x0, 0, x1 - x0, height, ToColour(0x4064C8FF));
                session.DrawLine(x0, 0, x0, height, fadeColour);
                session.DrawLine(x1, 0, x1, height, fadeColour);
            }
        }
    }

    private async Task LoadAudioWaveformAsync(AudioTrackRuntime track)
    {
        string? audioPath = track.Project.AudioPath;
        if (string.IsNullOrWhiteSpace(audioPath))
        {
            return;
        }

        track.WaveformPeaks = [];
        track.WaveformError = null;
        track.WaveformLoading = true;
        RefreshAudioTracks();
        try
        {
            track.WaveformPeaks = await Task.Run(() => AudioWaveformReader.ReadPeaks(audioPath));
        }
        catch (Exception ex) when (
            ex is IOException or
            InvalidDataException or
            UnauthorizedAccessException or
            NotSupportedException or
            ArgumentException or
            InvalidOperationException or
            NAudio.MmException or
            System.Runtime.InteropServices.COMException)
        {
            track.WaveformError = $"Waveform unavailable: {ex.Message}";
        }
        finally
        {
            track.WaveformLoading = false;
            RefreshAudioTracks();
        }
    }

    private Grid CreateAudioTrackName(string text, bool selected, int index)
    {
        var header = new Grid
        {
            Height = TimelineLaneHeight,
            Margin = new Thickness(0, 0, 6, TimelineLaneSpacing),
            Padding = new Thickness(8, 0, 2, 0),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(selected
                ? Windows.UI.Color.FromArgb(255, 0x2A, 0x32, 0x40)
                : Windows.UI.Color.FromArgb(255, 0x22, 0x26, 0x2E)),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(header, $"Audio track {index + 1}");
        header.Children.Add(new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xC7, 0xCD, 0xD7)),
        });
        header.Tapped += (_, _) => SelectAudioTrack(index);
        return header;
    }

    private void AudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
        {
            SelectAudioTrack(index);
        }
    }

    private async Task<string?> LoadAudioTracksAsync(IReadOnlyList<AudioTrackProject> tracks)
    {
        DisposeAudioTracks();
        foreach (AudioTrackProject project in tracks)
        {
            var runtime = new AudioTrackRuntime(CloneAudioTrack(project));
            _audioTracks.Add(runtime);
            if (string.IsNullOrWhiteSpace(project.AudioPath))
            {
                continue;
            }

            SoundEffectLibrary.TryRestore(project.AudioPath);
            if (!File.Exists(project.AudioPath))
            {
                runtime.LoadError = "source audio is missing";
                continue;
            }

            OpenAudioPlayer(runtime);
            if (runtime.HasSource)
            {
                await LoadAudioWaveformAsync(runtime);
                if (!HasAudioTags(project))
                {
                    await LoadAudioTagsAsync(runtime);
                }
            }
        }

        _selectedAudioTrackIndex = _audioTracks.Count > 0 ? 0 : -1;
        UpdateSelectedAudioTrack();
        RefreshAudioTracks();
        return _audioTracks.Any(track => track.LoadError is not null)
            ? "One or more audio sources are missing or unavailable. Select a track and use Relink all matching audio sources."
            : null;
    }

    private void DisposeAudioTracks()
    {
        foreach (AudioTrackRuntime track in _audioTracks)
        {
            track.Dispose();
        }

        _audioTracks.Clear();
        _selectedAudioTrackIndex = -1;
    }

    private void OpenAudioPlayer(AudioTrackRuntime track)
    {
        track.Dispose();
        track.LoadError = null;
        string? path = track.Project.AudioPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!File.Exists(path))
        {
            track.LoadError = "source audio is missing";
            return;
        }

        try
        {
            track.Player = new AudioClipPlayer(
                path, track.Project, _audioMixLayout, _audioPreviewBus, submix: GetPreviewSubmix(track.Project.BusId));
            if (!_isRestoringProject)
            {
                SyncAuxiliarySendPlayers(track);
            }
        }
        catch (Exception ex) when (
            IsFileAccessException(ex) ||
            ex is InvalidDataException or NotSupportedException or InvalidOperationException or NAudio.MmException)
        {
            track.Dispose();
            track.LoadError = $"source audio is unavailable: {ex.Message}";
        }
    }

    private static bool IsProjectFileException(Exception exception) =>
        exception is JsonException or InvalidDataException or IOException or
            UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException;

    private static bool IsFileAccessException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or
            ArgumentException or System.Runtime.InteropServices.COMException;

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_compoundPreparation is not null)
        {
            _compoundPreparation.Cancel();
            return;
        }
        if (!HasTimelineClips && !HasLoadedAudio && _frames.Count == 1 &&
            _frames.All(frame => frame.ExposureFrames == 1 && frame.Strokes.Count == 0 &&
                frame.LayerStrokes.Values.All(strokes => strokes.Count == 0) && frame.TextOverlays.Count == 0))
        {
            StatusText.Text = "Add a video, image, title, audio clip or ink animation before playback.";
            return;
        }

        if (_isPlaying)
        {
            PausePlayback();
        }
        else
        {
            await StartPlaybackAsync();
        }
    }

    private async Task StartPlaybackAsync()
    {
        FinishActiveEdit();
        double end = GetPlaybackEndSeconds();
        if (end > 0 && _timelinePosition.TotalSeconds >= end - (0.5 / _frameRate))
        {
            _timelinePosition = TimeSpan.Zero;
            SelectFrame(0, seekVideo: false);
        }

        if (!await PrepareCompoundPlaybackAsync(_timelinePosition) || _compoundWindowClosed)
        {
            return;
        }
        try
        {
            _audioPreviewBus.Play();
        }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException or IOException)
        {
            DisposeCompoundPlayback();
            StatusText.Text = $"Audio preview could not start: {ex.Message}";
            return;
        }

        _isPlaying = true;
        _timelineStartPosition = _timelinePosition;
        _timelineClock.Restart();
        SyncAudioTracks(_timelineStartPosition, startPlayback: true);
        SyncVideoPreview(_timelineStartPosition.TotalSeconds, forceSeek: true);
        _playbackTimer.Start();
        SetPlayButtonState(isPlaying: true);
        ObserveQuickStartAction(QuickStartAction.PlaybackStarted);
    }

    private void PreviousFrame_Click(object sender, RoutedEventArgs e)
    {
        SelectTimelineFrame(Math.Max(0, _playheadFramePosition - 1));
    }

    private void NextFrame_Click(object sender, RoutedEventArgs e)
    {
        SelectTimelineFrame(_playheadFramePosition + 1);
    }

    private void SelectTimelineFrame(int framePosition)
    {
        EnsureFrameExists(framePosition);
        _playheadFramePosition = framePosition;
        SelectFrame(
            InkTimeline.GetFrameIndexAtPosition(_frames, framePosition),
            seekVideo: false,
            preservePlayhead: true);
        SeekToCurrentFrame();
        UpdateFrameReadout();
    }

    private void AddFrame_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        int number = _frames.Max(frame => frame.Number) + 1;
        _frames.Add(new EditorFrame { Number = number });
        MarkEditChanged();
        CommitEdit();
        InvalidateVideoTimeline();
        SelectFrame(_frames.Count - 1);
    }

    private void DuplicateFrame_Click(object sender, RoutedEventArgs e)
    {
        InsertCelCopy(CurrentFrame);
    }

    private void DeleteFrame_Click(object sender, RoutedEventArgs e)
    {
        if (_frames.Count <= 1)
        {
            return;
        }

        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        _selectedFrameIndex = InkTimeline.DeleteFrame(_frames, _selectedFrameIndex);
        _playheadFramePosition = InkTimeline.GetStartFramePosition(_frames, _selectedFrameIndex);
        MarkEditChanged();
        CommitEdit();
        RefreshTimeline();
        RenderCurrentInk();
        SeekToCurrentFrame();
        UpdateFrameStatus();
    }

    private void ToggleKeyframe_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentFrame.DrawingLinkId.Length > 0)
        {
            StatusText.Text = "Linked drawings remain keyframes. Unlink this cel before removing its keyframe.";
            return;
        }
        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        CurrentFrame.IsKeyframe = !CurrentFrame.IsKeyframe;
        MarkEditChanged();
        CommitEdit();
        RefreshTimeline();
        UpdateFrameStatus();
    }

    private void InkInterpolation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringProject ||
            !CurrentFrame.IsKeyframe ||
            InkInterpolationSelector.SelectedItem is not ComboBoxItem { Tag: string modeText } ||
            !Enum.TryParse(modeText, out InkInterpolationMode mode) ||
            !Enum.IsDefined(mode))
        {
            return;
        }

        if (CurrentFrame.InterpolationMode == mode)
        {
            return;
        }

        BeginEdit();
        CurrentFrame.InterpolationMode = mode;
        MarkEditChanged();
        CommitEdit();
        RenderCurrentInk();
        StatusText.Text = $"Tween set to {modeText}.";
    }

    private void ExposureFrames_Changed(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (_isRestoringProject || !double.IsFinite(e.NewValue))
        {
            return;
        }

        int exposureFrames = (int)Math.Clamp(Math.Round(e.NewValue), 1, 999);
        if (CurrentFrame.ExposureFrames == exposureFrames)
        {
            return;
        }

        BeginEdit();
        CurrentFrame.ExposureFrames = exposureFrames;
        _playheadFramePosition = InkTimeline.GetStartFramePosition(_frames, _selectedFrameIndex);
        MarkEditChanged();
        RefreshTimeline();
        SeekToCurrentFrame();
    }

    private void ExposureFrames_LostFocus(object sender, RoutedEventArgs e)
    {
        FinishActiveEdit();
        UpdateFrameReadout();
    }

    private void UpdateInterpolationSelector()
    {
        _isRestoringProject = true;
        InkInterpolationSelector.IsEnabled = CurrentFrame.IsKeyframe &&
            _frames.Skip(_selectedFrameIndex + 1).Any(frame => frame.IsKeyframe);
        InkInterpolationSelector.SelectedItem = InkInterpolationSelector.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is string value &&
                Enum.TryParse(value, out InkInterpolationMode mode) &&
                mode == CurrentFrame.InterpolationMode);
        _isRestoringProject = false;
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        FinishActiveEdit();
        if (_undoHistory.Count == 0)
        {
            return;
        }

        PushHistory(_redoHistory, CreateProjectSnapshot());
        RestoreProjectState(_undoHistory.Pop());
        UpdateHistoryButtons();
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        FinishActiveEdit();
        if (_redoHistory.Count == 0)
        {
            return;
        }

        PushHistory(_undoHistory, CreateProjectSnapshot());
        RestoreProjectState(_redoHistory.Pop());
        UpdateHistoryButtons();
    }

    private void SelectPen_Click(object sender, RoutedEventArgs e)
    {
        FinishActiveEdit();
        _inkModifierTool = null;
        _isInkBucketFill = false;
        _isInkColourSampler = false;
        _isInkTextPicker = false;
        _isEraser = false;
        _inkShape = null;
        _isInkLasso = false;
        StatusText.Text = "Pen tool selected.";
        ObserveQuickStartAction(QuickStartAction.PenSelected);
    }

    private void SelectEraser_Click(object sender, RoutedEventArgs e)
    {
        FinishActiveEdit();
        _inkModifierTool = null;
        _isInkBucketFill = false;
        _isInkColourSampler = false;
        _isInkTextPicker = false;
        _isEraser = true;
        _inkShape = null;
        _isInkLasso = false;
        StatusText.Text = "Erase mode selected.";
    }

    private void InkEraserMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitialising)
        {
            return;
        }

        FinishActiveEdit();
        StatusText.Text = InkEraserModeSelector.SelectedIndex == 1
            ? "Partial eraser selected; only touched portions of active-layer strokes are removed."
            : "Whole-stroke eraser selected.";
    }

    private void FrameRate_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: ComboBoxItem item } ||
            !double.TryParse(item.Tag?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out double rate) ||
            !ProjectFrameRates.Supported.Contains(rate) ||
            rate == _frameRate)
        {
            return;
        }

        PausePlayback();
        FinishActiveEdit();
        int[] markerFrames;
        try
        {
            markerFrames = _timelineMarkers.Select(marker => TimelineMarkers.ConvertFrame(marker.Frame, _frameRate, rate)).ToArray();
        }
        catch (InvalidOperationException ex)
        {
            StatusText.Text = ex.Message;
            UpdateFrameRateSelector();
            return;
        }

        BeginEdit();
        VideoTimelineEditing.RescaleFrameRate(_videoTracks, _frameRate, rate);
        for (int index = 0; index < _timelineMarkers.Count; index++)
        {
            _timelineMarkers[index].Frame = markerFrames[index];
        }
        _frameRate = rate;
        UpdateSourceMonitorControls();
        MarkEditChanged();
        CommitEdit();
        SeekToCurrentFrame();
        RefreshVideoTimeline();
        UpdateExportProfileReadout();
        StatusText.Text = $"Timeline frame rate: {_frameRate:0} fps";
    }

    private void ExportResolution_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomExportDimensionsPanel is not null)
        {
            CustomExportDimensionsPanel.Visibility =
                ExportResolutionSelector.SelectedItem is ComboBoxItem { Tag: "Custom" }
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }

        UpdateFFmpegVideoOptions();
        UpdateExportProfileReadout();
        UpdateInkRulerReadout();
        InkSurface?.Invalidate();
    }

    private void UpdateExportProfileReadout()
    {
        if (ExportProfileReadout is null)
        {
            return;
        }

        double frameRate = GetExportFrameRate();
        if (!double.IsFinite(frameRate) || frameRate < 24 || frameRate > 120)
        {
            ExportProfileReadout.Text = "Choose an output frame rate from 24 to 120 fps.";
            return;
        }

        if (!TryGetExportProfile(frameRate, out VideoExportProfile profile))
        {
            ExportProfileReadout.Text =
                $"Choose valid output dimensions. Custom dimensions must be even, between 2 and {VideoExportProfile.MaximumCustomDimension:N0} pixels, with no more than {VideoExportProfile.MaximumCustomPixelCount:N0} pixels total.";
            return;
        }

        double megabits = ExportPlanning.GetVideoBitRate(profile, GetSelectedExportCodec(), (ExportQualitySlider?.Value ?? 50) / 100) / 1_000_000d;
        ExportProfileReadout.Text =
            $"{profile.Width} × {profile.Height} · {profile.FrameRate:0.###} fps · target {megabits:0.#} Mbps (~{megabits * 60 / 8:0} MB/min video)";
    }

    private InkGroupPlacement CurrentGroupPlacement() =>
        InkGroupLayout.Resolve(_inkLayerGroups, (float)InkSurface.ActualWidth, (float)InkSurface.ActualHeight,
            _playheadFramePosition)[CurrentInkLayer.GroupId];

    private bool TryGetLayerPoint(InkGroupPlacement group, Point point, out Point local)
    {
        local = point;
        if (group.IsVisible && group.Transform.IsIdentity) return true;
        if (!group.TryMapToLayer(new((float)point.X, (float)point.Y), (float)InkSurface.ActualWidth,
            (float)InkSurface.ActualHeight, out Vector2 mapped)) return false;
        local = new Point(mapped.X, mapped.Y);
        return true;
    }

    private void InkSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (InkTrackingPointerPressed(e)) return;
        if (_activePointerId is not null)
        {
            return;
        }

        if (_isInkBucketFill)
        {
            FillInkAtPoint(e.GetCurrentPoint(InkSurface).Position);
            e.Handled = true;
            return;
        }

        if (_isInkTextPicker)
        {
            var point = e.GetCurrentPoint(InkSurface).Position;
            SelectInkTextAtPoint(point.X, point.Y);
            e.Handled = true;
            return;
        }

        if (_isInkColourSampler)
        {
            var point = e.GetCurrentPoint(InkSurface).Position;
            SampleInkColour(point.X, point.Y, _samplePreviewColour);
            e.Handled = true;
            return;
        }

        if (!EnsureInkLayerEditable())
        {
            e.Handled = true;
            return;
        }

        var pointerPoint = e.GetCurrentPoint(InkSurface);
        _pointerGroup = CurrentGroupPlacement();
        if (!TryGetLayerPoint(_pointerGroup, pointerPoint.Position, out Point local))
        {
            StatusText.Text = "Start inside the transformed layer's drawing area.";
            e.Handled = true;
            return;
        }
        PausePlayback();
        if (_isInkLasso)
        {
            FinishActiveEdit();
            ClearInkSelection();
            _activePointerId = e.Pointer.PointerId;
            InkSurface.CapturePointer(e.Pointer);
            AddLassoPoint(local);
            e.Handled = true;
            return;
        }

        if (CurrentInkLayer.AlphaLock && !_isEraser &&
            !GetDisplayedLayerStrokes(_selectedFrameIndex, _activeInkLayerId).Any(stroke =>
                stroke.Any(point => !point.AlphaLocked && (point.BrushColour >> 24) > 0)))
        {
            StatusText.Text = "Alpha lock needs existing artwork on this cel. Turn it off to draw the first marks.";
            e.Handled = true;
            return;
        }

        ClearInkSelection();
        BeginEdit();
        PromoteInterpolatedFrameForEditing();
        _activePointerId = e.Pointer.PointerId;
        InkSurface.CapturePointer(e.Pointer);
        if (_isEraser)
        {
            EraseAt(local);
        }
        else
        {
            _activeStroke = [];
            CurrentStrokes.Add(_activeStroke);
            _activeSymmetricStroke = InkSymmetryToggle?.IsChecked == true ? [] : null;
            if (_activeSymmetricStroke is not null)
            {
                CurrentStrokes.Add(_activeSymmetricStroke);
            }

            if (_inkShape is not null)
            {
                _shapeStartPoint = local;
                UpdateInkShape(local);
            }
            else
            {
                AddPoint(local, pointerPoint.Properties.Pressure);
            }
        }

        e.Handled = true;
    }

    private void InkSurface_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (InkTrackingPointerMoved(e)) return;
        e.Handled = true;
        if (_activePointerId != e.Pointer.PointerId) return;
        var pointerPoint = e.GetCurrentPoint(InkSurface);
        if (!TryGetLayerPoint(_pointerGroup, pointerPoint.Position, out Point local))
        {
            // End the gesture rather than clamping outside points into a stroke along the layer edge.
            FinishActiveEdit();
            InkSurface.ReleasePointerCapture(e.Pointer);
            return;
        }
        if (_isInkLasso)
        {
            AddLassoPoint(local);
        }
        else if (_isEraser)
        {
            EraseAt(local);
        }
        else if (_inkShape is not null)
        {
            UpdateInkShape(local);
        }
        else
        {
            AddPoint(local, pointerPoint.Properties.Pressure);
        }
    }

    private void InkSurface_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (InkTrackingPointerReleased(e)) return;
        if (_activePointerId == e.Pointer.PointerId)
        {
            var pointerPoint = e.GetCurrentPoint(InkSurface);
            if (!TryGetLayerPoint(_pointerGroup, pointerPoint.Position, out Point local))
            {
                FinishActiveEdit();
                InkSurface.ReleasePointerCapture(e.Pointer);
                e.Handled = true;
                return;
            }
            if (_isInkLasso)
            {
                AddLassoPoint(local);
                FinishInkLasso();
            }
            else if (_isEraser)
            {
                EraseAt(local);
            }
            else
            {
                if (_inkShape is not null)
                {
                    UpdateInkShape(local);
                }
                else
                {
                    AddPoint(local, pointerPoint.Properties.Pressure, finalPoint: true);
                }
            }
            bool inkDrawn = !_isEraser && !_isInkLasso && _activeStroke is { Count: > 0 };
            InkSurface.ReleasePointerCapture(e.Pointer);
            FinishActiveEdit();
            if (inkDrawn) ObserveQuickStartAction(QuickStartAction.InkDrawn);
        }

        e.Handled = true;
    }

    private void InkSurface_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _inkTrackingPointer = null;
        FinishActiveEdit();
    }

    private void InkSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderCurrentInk();
    }

    private void AddInkText_Click(object sender, RoutedEventArgs e)
    {
        string text = InkTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusText.Text = "Enter text before adding an overlay.";
            return;
        }

        string fontFamily = InkTextFontSelector.SelectedItem is ComboBoxItem { Tag: string font }
            ? font
            : "Segoe UI";
        double fontSize = double.IsFinite(InkTextSizeBox.Value)
            ? Math.Clamp(InkTextSizeBox.Value, 6, 512)
            : 48;

        FinishActiveEdit();
        BeginEdit();
        CurrentFrame.TextOverlays.Add(new InkTextOverlay
        {
            Text = text,
            FontFamily = fontFamily,
            FontSize = fontSize,
            Colour = _brushColour,
        });
        MarkEditChanged();
        CommitEdit();
        RenderCurrentInk();
        StatusText.Text = $"Text overlay added to cel {CurrentFrame.Number}.";
    }

    private void RemoveInkText_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentFrame.TextOverlays.Count == 0)
        {
            StatusText.Text = "This cel has no text overlays.";
            return;
        }

        FinishActiveEdit();
        BeginEdit();
        CurrentFrame.TextOverlays.RemoveAt(CurrentFrame.TextOverlays.Count - 1);
        MarkEditChanged();
        CommitEdit();
        RenderCurrentInk();
        StatusText.Text = $"Last text overlay removed from cel {CurrentFrame.Number}.";
    }

    private void AddPoint(Point point, double pressure, bool finalPoint = false)
    {
        if (_activeStroke is null || InkSurface.ActualWidth <= 0 || InkSurface.ActualHeight <= 0)
        {
            return;
        }

        (double x, double y) = GetInkCanvasPosition(point, snapToGrid: false);
        var inkPoint = new InkPoint
        {
            X = x,
            Y = y,
            Pressure = Math.Clamp(pressure > 0 ? pressure : 0.5, 0, 1),
            BrushWidth = _brushWidth,
            BrushColour = _brushColour,
            BrushTexture = _inkModifierTool ?? (InkBrushTexture)InkBrushTextureSelector.SelectedIndex,
            AlphaLocked = CurrentInkLayer.AlphaLock,
        };
        inkPoint = InkStrokeEditing.Stabilise(inkPoint, _activeStroke.LastOrDefault(),
            finalPoint ? 0 : InkStabilisationSlider.Value);
        if (InkGridSnapToggle?.IsChecked == true)
        {
            inkPoint.X = InkStrokeEditing.SnapToGrid(inkPoint.X, _inkGridDivisions);
            inkPoint.Y = InkStrokeEditing.SnapToGrid(inkPoint.Y, _inkGridDivisions);
        }
        if (_activeStroke.Count == 0 ||
            _activeStroke[^1].X != inkPoint.X ||
            _activeStroke[^1].Y != inkPoint.Y ||
            _activeStroke[^1].Pressure != inkPoint.Pressure)
        {
            _activeStroke.Add(inkPoint);
            _activeSymmetricStroke?.Add(InkStrokeEditing.ReflectAcrossVerticalAxis(inkPoint));
            MarkEditChanged();
            RenderCurrentInk();
        }
    }

    private void EraseAt(Point point)
    {
        if (InkSurface.ActualWidth <= 0 || InkSurface.ActualHeight <= 0)
        {
            return;
        }

        double radius = InkEraserRadiusSlider.Value / Math.Sqrt(_pointerGroup.Transform.GetDeterminant());
        Point previous = _lastEraserPoint ?? point;
        double distance = Math.Sqrt(Math.Pow(point.X - previous.X, 2) + Math.Pow(point.Y - previous.Y, 2));
        int steps = Math.Max(1, (int)Math.Ceiling(distance / Math.Max(1, radius / 2)));
        bool changed = false;
        for (int step = 1; step <= steps; step++)
        {
            double t = (double)step / steps;
            changed |= InkStrokeEditing.Erase(CurrentStrokes,
                previous.X + (point.X - previous.X) * t, previous.Y + (point.Y - previous.Y) * t,
                InkSurface.ActualWidth, InkSurface.ActualHeight, radius,
                wholeStroke: InkEraserModeSelector.SelectedIndex == 0);
        }

        _lastEraserPoint = point;

        if (changed)
        {
            MarkEditChanged();
            RenderCurrentInk();
        }
    }

    private void RenderCurrentInk()
    {
        UpdateLipSyncReadout();
        RefreshInkTextSelection();
        InkSurface.Invalidate();
        CompositionSurface.Invalidate();
        UpdatePreviewEmptyState();
    }

    private void DrawInkOnionSkins(CanvasDrawingSession session, float width, float height,
        EditorProject project)
    {
        if (OnionSkinToggle?.IsChecked != true)
        {
            return;
        }

        double seconds = _playheadFramePosition / _frameRate;
        double opacity = OnionSkinOpacitySlider?.Value ?? 0.25;
        bool originalColours = OnionOriginalColoursToggle?.IsChecked == true;
        foreach (InkOnionGuide guide in InkOnionSkin.Plan(_frames.Count, _selectedFrameIndex,
            _onionPreviousCount, _onionNextCount, opacity, OnionFalloffSlider?.Value ?? 1))
        {
            uint? colour = originalColours ? null : guide.IsPrevious ? 0xFF00BFFFu : 0xFFFF69B4u;
            int guideFrame = InkTimeline.GetStartFramePosition(_frames, guide.FrameIndex);
            InkGroupLayout layout = InkGroupLayout.Resolve(project.InkLayerGroups, width, height, guideFrame);
            foreach (InkLayerProject layer in project.InkLayers.Where(layout.IsVisible))
            {
                if (!InkObjectMotion.IsVisible(layer.ObjectTracking, seconds) ||
                    !InkObjectMotion.IsSourceCurrent(layer.ObjectTracking, _videoTracks))
                {
                    continue;
                }

                TimelineCompositor.DrawInGroup(session, layout[layer.GroupId], () =>
                    InkObjectMotion.Draw(session, layer.ObjectTracking, seconds, width, height, drawing =>
                        TimelineCompositor.DrawInkStrokes(drawing,
                            InkCharacterRigs.Strokes(project, guide.FrameIndex, layer,
                                guideFrame / _frameRate, width, height),
                            point => ToColour(colour ?? point.BrushColour), width, height, 1, layer.Opacity * guide.Opacity)));
            }

            if (OnionTextToggle?.IsChecked != false)
            {
                foreach (InkTextOverlay overlay in _frames[guide.FrameIndex].TextOverlays)
                {
                    if (!InkObjectMotion.IsVisible(overlay.ObjectTracking, seconds) ||
                        !InkObjectMotion.IsSourceCurrent(overlay.ObjectTracking, _videoTracks))
                    {
                        continue;
                    }

                    InkObjectMotion.Draw(session, overlay.ObjectTracking, seconds, width, height, drawing =>
                        TimelineCompositor.DrawInkText(drawing, overlay, guide.Opacity, width, height, 1));
                }
            }
        }
    }

    private void InkSurface_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        InkGroupPlacement group = CurrentGroupPlacement();
        TimelineCompositor.DrawInGroup(args.DrawingSession, group, () => DrawInkSelection(args.DrawingSession, width, height));
        DrawSelectedInkText(args.DrawingSession, width, height);
        DrawInkRulers(args.DrawingSession, width, height);
        DrawInkTrackingBox(args.DrawingSession, width, height);
        TimelineCompositor.DrawInGroup(args.DrawingSession, group, () => DrawCharacterBones(args.DrawingSession, width, height));
    }

    private static Windows.UI.Color ToColour(uint argb) => TimelineCompositor.ToColour(argb);

    private void InkColour_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InkColourSelector.SelectedItem is ComboBoxItem { Tag: string colour } &&
            uint.TryParse(colour, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint argb))
        {
            _brushColour = argb;
            if (InkCustomColourPicker is not null)
            {
                InkCustomColourPicker.Color = ToColour(argb);
            }
        }
    }

    private void InkCustomColour_Changed(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_isInitialising)
        {
            return;
        }

        Windows.UI.Color colour = args.NewColor;
        _brushColour = ((uint)colour.A << 24) | ((uint)colour.R << 16) | ((uint)colour.G << 8) | colour.B;
        InkColourSelector.SelectedItem = InkColourSelector.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is string tag &&
                uint.TryParse(tag, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out uint argb) && argb == _brushColour);
    }

    private void SelectInkShape_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || !Enum.TryParse(name, out InkShape shape))
        {
            return;
        }

        FinishActiveEdit();
        _inkModifierTool = null;
        _isEraser = false;
        _inkShape = shape;
        _isInkBucketFill = false;
        _isInkColourSampler = false;
        _isInkTextPicker = false;
        _isInkLasso = false;
        StatusText.Text = $"{name} tool selected. Drag on the canvas; rectangles and ellipses use the inspector's solid-fill setting. Lines remain outlines.";
    }

    private void UpdateInkShape(Point point)
    {
        if (_activeStroke is null || _inkShape is not InkShape shape ||
            InkSurface.ActualWidth <= 0 || InkSurface.ActualHeight <= 0)
        {
            return;
        }

        (double x0, double y0) = GetInkCanvasPosition(_shapeStartPoint);
        (double x1, double y1) = GetInkCanvasPosition(point);
        List<InkPoint> points = InkStrokeEditing.CreateShape(shape,
            x0, y0, x1, y1, _brushWidth, _brushColour,
            filled: InkSolidFillCheckBox.IsChecked == true);
        foreach (InkPoint shapePoint in points)
        {
            shapePoint.BrushTexture = (InkBrushTexture)InkBrushTextureSelector.SelectedIndex;
            shapePoint.AlphaLocked = CurrentInkLayer.AlphaLock;
        }
        _activeStroke.Clear();
        _activeStroke.AddRange(points);
        SyncActiveSymmetricStroke();
        MarkEditChanged();
        RenderCurrentInk();
    }

    private void InkWidth_Changed(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialising)
        {
            _brushWidth = e.NewValue;
        }
    }

    private void OnionSkin_Click(object sender, RoutedEventArgs e)
    {
        RenderCurrentInk();
    }

    private void OnionSkinOpacity_Changed(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        RenderCurrentInk();
    }

    private void SelectFrame(int index, bool seekVideo = true, bool preservePlayhead = false)
    {
        if (index < 0 || index >= _frames.Count)
        {
            return;
        }

        if (!preservePlayhead)
        {
            _playheadFramePosition = InkTimeline.GetStartFramePosition(_frames, index);
        }

        if (index == _selectedFrameIndex)
        {
            if (CurrentFrame.TextOverlays.Any(text => text.ObjectTracking is { Enabled: true }) ||
                (!_isPlaying && _inkLayerGroups.Any(group => group.TransformKeyframes.Count > 0)))
            {
                RenderCurrentInk();
            }
            if (seekVideo)
            {
                SeekToCurrentFrame();
            }

            UpdateFrameReadout();
            return;
        }

        FinishActiveEdit();
        _selectedFrameIndex = index;
        RenderCurrentInk();
        if (seekVideo)
        {
            SeekToCurrentFrame();
        }

        InkTrackCanvas.Invalidate();
        UpdateFrameReadout();
        KeyframeButton.Content = CurrentFrame.IsKeyframe ? "Remove keyframe" : "Set keyframe";
        UpdateInterpolationSelector();
        UpdateFrameStatus();
    }

    private void SeekToCurrentFrame(bool updateTimeline = true)
    {
        TimeSpan position = TimeSpan.FromSeconds(_playheadFramePosition / _frameRate);
        if (_isPlaying && _compoundPlayback.Count > 0)
        {
            PausePlayback(position);
            _ = StartPlaybackAsync();
            return;
        }
        _timelinePosition = position;
        if (_isPlaying)
        {
            _timelineStartPosition = position;
            _timelineClock.Restart();
        }

        SyncAudioTracks(position, startPlayback: _isPlaying);
        SyncVideoPreview(position.TotalSeconds, forceSeek: true);
        if (updateTimeline)
            InvalidateVideoTimeline();
        else
            UpdateTrackPlayheads();
        FollowTrackPlayhead();
    }

    private void SyncAudioTracks(TimeSpan timelinePosition, bool startPlayback)
    {
        bool hasSolo = HasSoloAudio;
        foreach (AudioTrackRuntime track in _audioTracks)
        {
            if (track.Player is not AudioClipPlayer player)
            {
                continue;
            }

            player.SetSoloSuppressed((hasSolo && !track.Project.Solo) || !AudioBuses.IsAudible(_audioBuses, track.Project.BusId));
            foreach (AudioAuxSendProject send in track.Project.AuxSends ?? [])
            {
                if (track.AuxiliaryPlayers.TryGetValue(send.Id, out AudioClipPlayer? sendPlayer))
                {
                    sendPlayer.SetSoloSuppressed((hasSolo && !track.Project.Solo) ||
                        !AudioBuses.IsAudible(_audioBuses, send.BusId));
                }
            }
            if (IsOriginalPreview)
            {
                player.Pause();
                foreach (AudioClipPlayer sendPlayer in track.AuxiliaryPlayers.Values)
                {
                    sendPlayer.Pause();
                }

                continue;
            }

            double clipOffset = timelinePosition.TotalSeconds - AudioClipEditing.GetClipStartSeconds(track.Project, _frameRate);
            double clipDuration = AudioClipEditing.GetTimelineDuration(track.Project, player.DurationSeconds);
            if (clipOffset < 0 || clipOffset >= clipDuration)
            {
                player.Pause();
                foreach (AudioClipPlayer sendPlayer in track.AuxiliaryPlayers.Values)
                {
                    sendPlayer.Pause();
                }

                if (clipOffset < 0)
                {
                    player.Seek(track.Project.SourceInSeconds);
                    foreach (AudioClipPlayer sendPlayer in track.AuxiliaryPlayers.Values)
                    {
                        sendPlayer.Seek(track.Project.SourceInSeconds);
                    }
                }

                continue;
            }

            double sourcePosition = AudioClipEditing.TimelineToSourceSeconds(track.Project, clipOffset);
            if (startPlayback)
            {
                if (!player.IsPlaying || Math.Abs(player.AudiblePositionSeconds - sourcePosition) > 0.25)
                {
                    player.Seek(sourcePosition);
                }

                player.Play();
                foreach (AudioClipPlayer sendPlayer in track.AuxiliaryPlayers.Values)
                {
                    if (!sendPlayer.IsPlaying || Math.Abs(sendPlayer.AudiblePositionSeconds - sourcePosition) > 0.25)
                    {
                        sendPlayer.Seek(sourcePosition);
                    }

                    sendPlayer.Play();
                }
            }
            else
            {
                player.Pause();
                player.Seek(sourcePosition);
                foreach (AudioClipPlayer sendPlayer in track.AuxiliaryPlayers.Values)
                {
                    sendPlayer.Pause();
                    sendPlayer.Seek(sourcePosition);
                }
            }
        }
        SyncCompoundPlayback(timelinePosition, startPlayback);
    }

    private bool HasLoadedAudio => _audioTracks.Any(track => track.HasSource);

    private TimeSpan? GetAudioTimelineEnd()
    {
        double[] ends = _audioTracks
            .Where(track => track.HasSource && track.SourceDurationSeconds > 0)
            .Select(track =>
                AudioClipEditing.GetClipStartSeconds(track.Project, _frameRate) +
                AudioClipEditing.GetTimelineDuration(track.Project, track.SourceDurationSeconds))
            .Where(end => end > 0)
            .ToArray();
        return ends.Length == 0 ? null : TimeSpan.FromSeconds(ends.Max());
    }

    private EditorProject CreateProjectSnapshot()
    {
        List<AudioTrackProject> tracks = _audioTracks.Select(track => CloneAudioTrack(track.Project)).ToList();
        List<TimelineTrackProject> videoTracks = _videoTracks.Select(VideoTimelineEditing.Clone).ToList();
        LinkedAudioVideoEditing.ClearMissingLinks(videoTracks, tracks);
        AudioTrackProject? firstLoadedTrack = tracks.FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.AudioPath));
        var snapshot = new EditorProject
        {
            FrameRate = _frameRate,
            CanvasSize = _projectCanvasSize,
            Colour = _projectColour,
            VideoTracks = videoTracks,
            VideoMulticamGroups = _videoMulticamGroups.Select(VideoMulticamEditing.Clone).ToList(),
            Markers = _timelineMarkers.Select(TimelineMarkers.Clone).ToList(),
            AudioPath = firstLoadedTrack?.AudioPath,
            AudioVolume = firstLoadedTrack?.Volume ?? 1,
            AudioMuted = firstLoadedTrack?.Muted ?? false,
            AudioTracks = tracks,
            AudioMixLayout = _audioMixLayout,
            AudioBuses = _audioBuses.Select(AudioBuses.Clone).ToList(),
            InkLayers = _inkLayers.Select(CloneInkLayer).ToList(),
            InkLayerGroups = _inkLayerGroups.Select(InkLayerGrouping.Clone).ToList(),
            CharacterRig = _characterRig is null ? null : InkCharacterRigs.Clone(_characterRig),
            ActiveInkLayerId = _activeInkLayerId,
            CompositeGraph = _compositeGraph is null ? null : InkCompositeGraphs.Clone(_compositeGraph),
            SelectedFrameIndex = _selectedFrameIndex,
            Frames = _frames.Select(CloneFrame).ToList(),
        };
        if (_pendingEdit is not null && _pendingEditChanged)
        {
            InkLinkedCels.Synchronise(snapshot.Frames, _pendingEdit.Frames, _selectedFrameIndex);
        }
        return snapshot;
    }

    private static AudioTrackProject CloneAudioTrack(AudioTrackProject track) => AudioClipEditing.Clone(track);

    private static InkLayerProject CloneInkLayer(InkLayerProject layer) => InkEditing.CloneLayer(layer);

    private static bool HasAudioTags(AudioTrackProject project) =>
        project.TagsInitialised ||
        !string.IsNullOrWhiteSpace(project.Title) ||
        !string.IsNullOrWhiteSpace(project.Artist) ||
        !string.IsNullOrWhiteSpace(project.Album) ||
        !string.IsNullOrWhiteSpace(project.Genre) ||
        !string.IsNullOrWhiteSpace(project.Comments) ||
        project.Year > 0;

    private static EditorFrame CloneFrame(EditorFrame frame) => InkEditing.Clone(frame, preserveDrawingLink: true);

    private void RestoreProjectState(EditorProject project)
    {
        string? selectedGroupId = SelectedGroupId(InkLayerGroupSelector);
        ClearAudioMasterAnalysis();
        PausePlayback();
        DisposeVst3Editors();
        _isRestoringProject = true;
        _frames.Clear();
        _frames.AddRange(project.Frames.Select(CloneFrame));
        _inkLayers.Clear();
        _inkLayers.AddRange(project.InkLayers.Select(CloneInkLayer));
        _inkLayerGroups.Clear();
        _inkLayerGroups.AddRange(project.InkLayerGroups.Select(InkLayerGrouping.Clone));
        _activeInkLayerId = project.ActiveInkLayerId;
        _characterRig = project.CharacterRig is null ? null : InkCharacterRigs.Clone(project.CharacterRig);
        _compositeGraph = project.CompositeGraph is null ? null : InkCompositeGraphs.Clone(project.CompositeGraph);
        _selectedFrameIndex = project.SelectedFrameIndex;
        _frameRate = project.FrameRate;
        _projectCanvasSize = project.CanvasSize;
        UpdateProjectCanvasControls();
        _projectColour = project.Colour;
        UpdateProjectColourControls();
        RestoreVideoTracks(project.VideoTracks);
        _videoMulticamGroups.Clear();
        _videoMulticamGroups.AddRange(project.VideoMulticamGroups.Select(VideoMulticamEditing.Clone));
        _timelineMarkers.Clear();
        _timelineMarkers.AddRange(project.Markers.Select(TimelineMarkers.Clone));
        _audioMixLayout = project.AudioMixLayout;
        _audioBuses.Clear();
        _audioBuses.AddRange(project.AudioBuses.Select(AudioBuses.Clone));
        RestoreAudioTrackModels(project.AudioTracks);
        SyncPreviewSubmixes();
        UpdateAudioMixLayoutSelector();
        RefreshInkLayers(_inkLayerGroups.Any(group => group.Id == selectedGroupId) ? selectedGroupId : null);
        RefreshCompositeGraphEditor();
        _isRestoringProject = false;
        _activePointerId = null;
        _activeStroke = null;
        _activeSymmetricStroke = null;
        _pendingEdit = null;
        _pendingEditChanged = false;
        _playheadFramePosition = InkTimeline.GetStartFramePosition(_frames, _selectedFrameIndex);
        _timelinePosition = TimeSpan.FromSeconds(_playheadFramePosition / _frameRate);
        RenderCurrentInk();
        SeekToCurrentFrame();
        RefreshTimeline();
        RefreshVideoTimeline();
        UpdateFrameStatus();
        UpdateFrameRateSelector();
    }

    private void RestoreAudioTrackModels(IReadOnlyList<AudioTrackProject> projects)
    {
        AudioTrackRuntime[] previousTracks = _audioTracks.ToArray();
        var restoredTracks = new List<AudioTrackRuntime>(projects.Count);
        for (int index = 0; index < projects.Count; index++)
        {
            AudioTrackProject project = projects[index];
            if (index < previousTracks.Length &&
                string.Equals(previousTracks[index].Project.AudioPath, project.AudioPath, StringComparison.OrdinalIgnoreCase))
            {
                AudioTrackRuntime reused = previousTracks[index];
                reused.Project = CloneAudioTrack(project);
                reused.Player?.Update(reused.Project, _audioMixLayout);
                foreach (AudioClipPlayer player in reused.AuxiliaryPlayers.Values)
                {
                    player.Dispose();
                }

                reused.AuxiliaryPlayers.Clear();
                restoredTracks.Add(reused);
            }
            else
            {
                var restored = new AudioTrackRuntime(CloneAudioTrack(project));
                OpenAudioPlayer(restored);
                AudioTrackRuntime? sameSource = previousTracks.FirstOrDefault(previous =>
                    previous.WaveformPeaks.Length > 0 &&
                    string.Equals(previous.Project.AudioPath, project.AudioPath, StringComparison.OrdinalIgnoreCase));
                restored.WaveformPeaks = sameSource?.WaveformPeaks ?? [];
                restoredTracks.Add(restored);
            }
        }

        foreach (AudioTrackRuntime removed in previousTracks.Except(restoredTracks))
        {
            removed.Dispose();
        }

        _audioTracks.Clear();
        _audioTracks.AddRange(restoredTracks);
        _selectedAudioTrackIndex = _audioTracks.Count == 0 ? -1 : Math.Clamp(_selectedAudioTrackIndex, 0, _audioTracks.Count - 1);
        UpdateSelectedAudioTrack();
        RefreshAudioTracks();
    }

    private void BeginEdit()
    {
        if (_compoundPreparation is not null ||
            (_isPlaying && _videoTracks.Any(track => track.Kind == TimelineTrackKind.Compound)))
        {
            PausePlayback();
        }
        if (_pendingEdit is null)
        {
            _pendingEdit = CreateProjectSnapshot();
            _pendingEditChanged = false;
        }
    }

    private void MarkEditChanged()
    {
        LinkedAudioVideoEditing.ClearMissingLinks(_videoTracks, _audioTracks.Select(track => track.Project));
        VideoTransitions.ClearInvalid(_videoTracks, _frameRate);
        VideoTransformKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoCropKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoOpacityKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoClipVolumeKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoClipBalanceKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoColourGradingKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoVignetteKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoBlurKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoSharpenKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoChromaKeyKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoChromaKeyEnabledKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoClipFlipKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoMaskInversionKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoMaskShapeKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoChromaKeyColourKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoChromaKeyFeatherKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoChromaKeySpillKeyframes.ClearInvalid(_videoTracks, _frameRate);
        VideoClipMask.ClearInvalid(_videoTracks, _frameRate);
        VideoMaskFeatherKeyframes.ClearInvalid(_videoTracks, _frameRate);
        ClearAudioMasterAnalysis();
        _pendingEditChanged = true;
        UnsavedIndicator.Visibility = Visibility.Visible;
    }

    private void CommitEdit()
    {
        var existingVideoTrackIds = _videoTracks
            .Where(track => track.Kind == TimelineTrackKind.Video)
            .Select(track => track.Id)
            .ToHashSet(StringComparer.Ordinal);
        VideoMulticamEditing.RemoveMissingTracks(_videoMulticamGroups, existingVideoTrackIds);
        if (_pendingEdit is not null && _pendingEditChanged)
        {
            InkLinkedCels.Synchronise(_frames, _pendingEdit.Frames, _selectedFrameIndex);
            PushHistory(_undoHistory, _pendingEdit);
            _redoHistory.Clear();
            UpdateHistoryButtons();
        }

        _pendingEdit = null;
        _pendingEditChanged = false;
    }

    private void FinishActiveEdit()
    {
        if (_titleGesture is not null)
        {
            FinishTitleGesture();
            TitleAdornerSurface.ReleasePointerCaptures();
        }
        if (_activeStroke is { Count: 0 })
        {
            CurrentStrokes.Remove(_activeStroke);
        }
        if (_activeSymmetricStroke is { Count: 0 })
        {
            CurrentStrokes.Remove(_activeSymmetricStroke);
        }

        _activePointerId = null;
        _activeStroke = null;
        _activeSymmetricStroke = null;
        _lastEraserPoint = null;
        if (_inkLasso.Count > 0)
        {
            _inkLasso.Clear();
            InkSurface.Invalidate();
        }
        CommitEdit();
    }

    private void ClearHistory()
    {
        ClearAudioMasterAnalysis();
        _undoHistory.Clear();
        _redoHistory.Clear();
        _pendingEdit = null;
        _pendingEditChanged = false;
        UpdateHistoryButtons();
    }

    private static void PushHistory(Stack<EditorProject> history, EditorProject project)
    {
        history.Push(project);
        if (history.Count <= MaximumHistoryEntries)
        {
            return;
        }

        EditorProject[] retainedSnapshots = history.Take(MaximumHistoryEntries).Reverse().ToArray();
        history.Clear();
        foreach (EditorProject snapshot in retainedSnapshots)
        {
            history.Push(snapshot);
        }
    }

    private void UpdateHistoryButtons()
    {
        UndoButton.IsEnabled = _undoHistory.Count > 0;
        RedoButton.IsEnabled = _redoHistory.Count > 0;
    }

    private void PlaybackTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (!_isPlaying)
        {
            return;
        }

        if (Environment.TickCount64 - _lastAudioMeterTick >= 100)
        {
            UpdateAudioMeter();
            UpdateLiveAudioSpectrum();
            _lastAudioMeterTick = Environment.TickCount64;
        }

        TimeSpan position = _timelineStartPosition + _timelineClock.Elapsed;
        double end = GetPlaybackEndSeconds();
        if (end > 0 && position.TotalSeconds >= end)
        {
            PausePlayback(TimeSpan.FromSeconds(end));
            return;
        }

        _timelinePosition = position;
        SyncAudioTracks(position, startPlayback: true);
        SyncVideoPreview(position.TotalSeconds, forceSeek: false);
        int framePosition = Math.Max(0, (int)Math.Floor(position.TotalSeconds * _frameRate));
        if (framePosition == _playheadFramePosition)
        {
            return;
        }
        int previousFrameCount = _frames.Count;
        EnsureFrameExists(framePosition);
        _playheadFramePosition = framePosition;
        SelectFrame(
            InkTimeline.GetFrameIndexAtPosition(_frames, framePosition),
            seekVideo: false,
            preservePlayhead: true);
        CompositionSurface.Invalidate();
        if (_frames.Count != previousFrameCount)
            InvalidateVideoTimeline();
        else
            UpdateTrackPlayheads();
    }

    private void EnsureFrameExists(int framePosition)
    {
        int totalExposureFrames = InkTimeline.GetTotalExposureFrames(_frames);
        while (totalExposureFrames <= framePosition)
        {
            var frame = new EditorFrame { Number = _frames.Count + 1 };
            _frames.Add(frame);
            totalExposureFrames++;
            UnsavedIndicator.Visibility = Visibility.Visible;
        }
    }

    private void PausePlayback(TimeSpan? finalPosition = null)
    {
        _compoundPreparation?.Cancel();
        if (!_isPlaying)
        {
            DisposeCompoundPlayback();
            return;
        }

        _previewMediaPlayer.Pause();
        foreach (AudioTrackRuntime track in _audioTracks)
        {
            track.Player?.Pause();
        }
        _audioPreviewBus.Pause();
        DisposeCompoundPlayback();

        if (_timelineClock.IsRunning)
        {
            _timelinePosition = finalPosition ?? _timelineStartPosition + _timelineClock.Elapsed;
            _timelineClock.Stop();
        }

        _playbackTimer.Stop();
        _isPlaying = false;
        _playheadFramePosition = Math.Max(0, (int)Math.Floor(_timelinePosition.TotalSeconds * _frameRate + 1e-6));
        SelectFrame(InkTimeline.GetFrameIndexAtPosition(_frames, _playheadFramePosition),
            seekVideo: false, preservePlayhead: true);
        SyncVideoPreview(_playheadFramePosition / _frameRate, forceSeek: true);
        UpdateFrameReadout();
        CompositionSurface.Invalidate();
        UpdateAudioMeter();
        UpdateLiveAudioSpectrum(clear: true);
        InvalidateVideoTimeline();
        SetPlayButtonState(isPlaying: false);
    }

    private void PromoteInterpolatedFrameForEditing()
    {
        List<List<InkPoint>> currentStrokes = CurrentStrokes;
        if (CurrentFrame.IsKeyframe || currentStrokes.Count > 0)
        {
            return;
        }

        IReadOnlyList<List<InkPoint>> displayed = GetDisplayedLayerStrokes(_selectedFrameIndex, _activeInkLayerId);
        if (_isEraser && displayed.Count == 0)
        {
            return;
        }

        if (displayed.Count > 0)
        {
            currentStrokes.AddRange(displayed
                .Select(stroke => stroke.Select(point => new InkPoint
                {
                    X = point.X,
                    Y = point.Y,
                    Pressure = point.Pressure,
                    BrushWidth = point.BrushWidth,
                    BrushColour = point.BrushColour,
                    BrushTexture = point.BrushTexture,
                    IsFilled = point.IsFilled,
                    AlphaLocked = point.AlphaLocked,
                }).ToList())
                .ToList());
        }

        CurrentFrame.IsKeyframe = true;
        MarkEditChanged();
        RefreshTimeline();
        UpdateFrameStatus();
    }

    private void RefreshTimeline()
    {
        RefreshInkCelGroups();
        _interpolatedFrameIndices.Clear();
        _interpolatedFrameIndices.UnionWith(InkAnimation.GetInterpolatedFrameIndices(
            _frames,
            frame => GetLayerStrokes(frame, _activeInkLayerId)));
        InkTrackNameText.Text = CurrentInkLayer.Name;
        UpdateFrameReadout();
        KeyframeButton.Content = CurrentFrame.IsKeyframe ? "Remove keyframe" : "Set keyframe";
        UpdateInterpolationSelector();
        InvalidateVideoTimeline();
    }

    private void AudioVolume_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isInitialising || _isRestoringProject ||
            _selectedAudioTrackIndex < 0 ||
            _selectedAudioTrackIndex >= _audioTracks.Count)
        {
            return;
        }

        AudioTrackRuntime track = _audioTracks[_selectedAudioTrackIndex];
        track.Project.Volume = e.NewValue;
        ClearAudioMasterAnalysis();
        UpdateAudioTrackPlayers(track);
        UnsavedIndicator.Visibility = Visibility.Visible;
    }

    private void AudioMute_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitialising || _isRestoringProject ||
            _selectedAudioTrackIndex < 0 ||
            _selectedAudioTrackIndex >= _audioTracks.Count)
        {
            return;
        }

        AudioTrackRuntime track = _audioTracks[_selectedAudioTrackIndex];
        track.Project.Muted = AudioMuteButton.IsChecked == true;
        ClearAudioMasterAnalysis();
        UpdateAudioTrackPlayers(track);
        UnsavedIndicator.Visibility = Visibility.Visible;
    }

    private void MainWindow_Closed(object sender, WindowEventArgs e)
    {
        _timelineScrubTimer?.Stop();
        _timelineScrubRequests.Reset();
        CloseLanForWindow();
        _colourImportClosed = true;
        _colourImportCancellation?.Cancel();
        _compoundWindowClosed = true;
        _compoundPreparation?.Cancel();
        DisposeCompoundPlayback();
        DisposeVst3Editors();
        CloseQuickStartGuide();
        _inkTrackingCancellation?.Cancel();
        _opticalFlowClosed = true;
        _opticalFlowCancellation?.Cancel();
        StopAudioRecordingForClose();
        CloseAudioMonitoring();
        _mediaBinClosed = true;
        _mediaDiscoveryCancellation?.Cancel();
        _mediaDiscoveryCancellation = null;
        _sampleWaveformClosed = true;
        ClearSampleWaveform();
        _audioMasterClosed = true;
        ClearAudioMasterAnalysis();
        CancelSpeechSubtitles();
        CancelSubtitleTranslation();
        SaveEditorLayout();
        _exportJobsClosed = true;
        _exportJobsTimer?.Stop();
        _audioSpectrumCancellation?.Cancel();
        _audioSpectrumCancellation = null;
        _playbackTimer.Stop();
        DisposeAudioTracks();
        if (_hdrDisplayInformation is not null)
        {
            _hdrDisplayInformation.AdvancedColorInfoChanged -= HdrDisplayInformation_AdvancedColorInfoChanged;
            _hdrDisplayInformation.Dispose();
            _hdrDisplayInformation = null;
        }
        DisposeVideoTimeline();
        _audioPreviewBus.PlaybackStopped -= AudioPreviewBus_PlaybackStopped;
        DisposePreviewSubmixes();
        _audioPreviewBus.Dispose();
    }

    private sealed class AudioTrackRuntime(AudioTrackProject project) : IDisposable
    {
        public AudioTrackProject Project { get; set; } = project;
        public AudioClipPlayer? Player { get; set; }
        public Dictionary<string, AudioClipPlayer> AuxiliaryPlayers { get; } = new(StringComparer.Ordinal);
        public bool HasSource => Player is not null;
        public double SourceDurationSeconds => Player?.DurationSeconds ?? 0;
        public string? LoadError { get; set; }
        public float[] WaveformPeaks { get; set; } = [];
        public string? WaveformError { get; set; }
        public bool WaveformLoading { get; set; }

        public void Dispose()
        {
            foreach (AudioClipPlayer player in AuxiliaryPlayers.Values)
            {
                player.Dispose();
            }

            AuxiliaryPlayers.Clear();
            Player?.Dispose();
            Player = null;
        }
    }

    private void UpdateFrameStatus()
    {
        KeyframeStatus.Text = CurrentFrame.IsKeyframe
            ? $"Keyframe set at cel {CurrentFrame.Number}."
            : InkAnimation.IsInterpolated(_frames, _selectedFrameIndex, frame => GetLayerStrokes(frame, _activeInkLayerId))
                ? $"Interpolated drawing at cel {CurrentFrame.Number}."
                : CurrentStrokes.Count > 0
                    ? $"Hand-drawn exposure on cel {CurrentFrame.Number}."
                    : "No ink on this frame";
    }

    private void UpdateFrameReadout()
    {
        FrameReadout.Text = $"F {_playheadFramePosition + 1:000} · C{CurrentFrame.Number:000}";
        if (!_isPlaying && InkGroupKeyframeStatus is not null && SelectedInkGroup is { } group &&
            group.TransformKeyframes.Count > 0)
        {
            UpdateInkGroupTransformControls(group);
        }
        bool wasRestoringProject = _isRestoringProject;
        if (ExposureFramesBox.FocusState == Microsoft.UI.Xaml.FocusState.Unfocused)
        {
            _isRestoringProject = true;
            ExposureFramesBox.Value = CurrentFrame.ExposureFrames;
            _isRestoringProject = wasRestoringProject;
        }
        DeleteFrameButton.IsEnabled = _frames.Count > 1;
    }

    private void UpdateFrameRateSelector()
    {
        foreach (ComboBoxItem item in FrameRateSelector.Items.OfType<ComboBoxItem>())
        {
            if (double.TryParse(item.Tag?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out double rate) &&
                rate == _frameRate)
            {
                FrameRateSelector.SelectedItem = item;
                break;
            }
        }
        UpdateExportProfileReadout();
    }

}
