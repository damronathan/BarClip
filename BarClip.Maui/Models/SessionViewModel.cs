using BarClip.Core.Helpers;
using BarClip.Core.Interfaces;
using BarClip.Core.Repositories;
using BarClip.Core.Services;
using BarClip.Data.Schema;
using BarClip.Maui.Interfaces;
using BarClip.Maui.Services;
using BarClip.Models.Requests;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using static BarClip.Core.Helpers.FileHelper;

namespace BarClip.Maui.Models;

public partial class SessionViewModel : ObservableObject, IVideoLiftActions
{
    private readonly IVideoService _videoService;
    private readonly IVideoEditor _videoEditor;
    private readonly LiftService _liftService;
    private readonly SessionService _sessionService;
    private readonly UploadService _uploadService;
    private readonly VideoPickerService _picker;

    private Guid _sessionId;
    private FileHelper.SessionFolderPaths _sessionFolderPaths;

    [ObservableProperty]
    private double _progress;
        
    [ObservableProperty]
    private bool _isProcessing;


    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    private string? _sessionTitle;

    [ObservableProperty]
    private bool _isSessionProcessed;

    [ObservableProperty]
    private bool _hasVideos;

    public bool CanCreateFullVideo => HasVideos && !IsSessionProcessed;

    partial void OnHasVideosChanged(bool value) => OnPropertyChanged(nameof(CanCreateFullVideo));
    partial void OnIsSessionProcessedChanged(bool value) => OnPropertyChanged(nameof(CanCreateFullVideo));

    public ObservableCollection<LiftVideoViewModel> LiftVideos { get; } = new();
    public ObservableCollection<OriginalVideo> OriginalVideos { get; } = new();

    public event Func<string, string, string, Task<bool>> ConfirmRequested;
    public event Func<string, string, string, Task> AlertRequested;
    public event Action NavigateBackRequested;
    public event Action<string> NavigateToPlayerRequested;
    public event Action<Guid> NavigateToSessionRequested;
    public event Func<string, string, string[], Task<string>>? ActionSheetRequested;


    public SessionViewModel(
        IVideoService videoService,
        IVideoEditor videoEditor,
        LiftService liftService,
        SessionService sessionService,
        UploadService uploadService,
        VideoPickerService picker)
    {
        _videoService = videoService;
        _videoEditor = videoEditor;
        _liftService = liftService;
        _sessionService = sessionService;
        _uploadService = uploadService;
        _picker = picker;
    }

    public async Task InitializeAsync(Guid sessionId)
    {
        _sessionId = sessionId;
        await LoadLiftVideos();
        IsSessionProcessed = File.Exists(Path.Combine(_sessionFolderPaths.Session, $"{_sessionId}.MOV"));
        _sessionTitle = await _sessionService.GetSessionTitle(sessionId);
    }
    private async Task LoadLiftVideos()
    {
        await LoadVideosAsync();
        await CreateLiftVideoViewModelsAsync();
    }

    private async Task LoadVideosAsync()
    {
        _sessionFolderPaths = FileHelper.CreateSessionFolders(FileSystem.AppDataDirectory, _sessionId);

        try
        {
            OriginalVideos.Clear();
            var allVideos = await _videoService.GetOriginalVideosForSession(_sessionId);
            foreach (var video in allVideos.OrderBy(v => v.CreatedTime))
                OriginalVideos.Add(video);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading videos for session {_sessionId}: {ex.Message}");
        }
    }

    private async Task CreateLiftVideoViewModelsAsync()
    {
        LiftVideos.Clear();
        int currentVideo = 0;

        foreach (var video in OriginalVideos)
        {
            currentVideo++;
            var lift = await _liftService.GetLiftByOriginalVideoId(video.Id, _sessionId);
            lift.SessionId = _sessionId;

            LiftVideos.Add(new LiftVideoViewModel(this)
            {
                Video = video,
                Lift = lift,
                ThumbnailPath = Path.Combine(_sessionFolderPaths.Thumbnails, $"{video.Id}.png"),
                VideoPath = Path.Combine(_sessionFolderPaths.Original, $"{video.Id}.MOV"),
                CompressedPath = Path.Combine(_sessionFolderPaths.Compressed, $"compressed_{video.Id}.MOV"),
                Order = currentVideo,
                IsProcessed = video.IsProcessed
            });
        }
        HasVideos = LiftVideos.Any();
    }
    public async Task ProcessLiftVideoAsync(LiftVideoViewModel vm)
    {
        var index = LiftVideos.IndexOf(vm) + 1;

        var processedPath = Path.Combine(_sessionFolderPaths.Processed, $"{vm.Video.Id}.MOV");
        var originalPath = Path.Combine(_sessionFolderPaths.Original, $"{vm.Video.Id}.MOV");



        if (File.Exists(processedPath))
        {
            if (!vm.IsProcessed)
            {
                vm.IsProcessed = true;
                await _videoService.UpdateOriginalVideo(vm.Video);

                bool playVideo = await (ConfirmRequested?.Invoke(
                    "Already Trimmed",
                    "This video has already been trimmed. Would you like to play it?",
                    "Play") ?? Task.FromResult(false));

                if (playVideo)
                    NavigateToPlayerRequested?.Invoke(processedPath);

                return;
            }

            NavigateToPlayerRequested?.Invoke(processedPath);
            return;
        }

        if (vm.Video.IsProcessed && !File.Exists(processedPath))
        {
            NavigateToPlayerRequested?.Invoke(originalPath);
            return;
        }

        IsProcessing = true;
        Progress = 0;

        StatusText = "Trimming video...";

        var videoProgress = new Progress<double>(value => Progress = value);

        try
        {
            DeviceDisplay.Current.KeepScreenOn = true;
            await _liftService.UpdateLift(vm.Lift);
            var processedVideo = await Task.Run(() => _videoEditor.ProcessVideo(
                _sessionFolderPaths,
                new OriginalVideoRequest
                {
                    Id = vm.Video.Id,
                    FilePath = vm.VideoPath,
                    CompressedPath = vm.CompressedPath,
                    LifterFilter = vm.Lift.LifterFilter,
                    WeightKg = vm.Lift.WeightKg,
                    LiftNumber = index
                }, videoProgress));

            vm.IsProcessed = true;
            await _videoService.UpdateOriginalVideo(vm.Video);

            NavigateToPlayerRequested?.Invoke(processedVideo.FilePath);
        }
        catch (OutOfSpaceException)
        {
            await (AlertRequested?.Invoke(
                "Not Enough Storage",
                "Your device is out of storage. Free up some space and try again.",
                "OK") ?? Task.CompletedTask);
        }
        catch (Exception ex)
        {
            // Any other failure (AVFoundation errors, corrupt video, etc.): report it and show
            // an alert instead of letting the exception crash the app.
            SentrySdk.CaptureException(ex);

            await (AlertRequested?.Invoke(
                "Trim Failed",
                "Something went wrong while trimming this video. If your phone is low on storage, free up some space and try again.",
                "OK") ?? Task.CompletedTask);
        }
        finally
        {
            IsProcessing = false;
            DeviceDisplay.Current.KeepScreenOn = false;
        }
    }
    public async Task SaveLiftVideoAsync(LiftVideoViewModel vm)
    {
        if (ActionSheetRequested is null)
            return;

        var fileName = $"{vm.Video.Id}.MOV";
        var trimmedPath = Path.Combine(_sessionFolderPaths.Processed, fileName);
        var originalPath = Path.Combine(_sessionFolderPaths.Original, fileName);

        var options = new Dictionary<string, string>();
        if (File.Exists(trimmedPath))
            options["Save Trimmed"] = trimmedPath;
        if (File.Exists(originalPath))
            options["Save Original"] = originalPath;

        if (options.Count == 0)
        {
            await (AlertRequested?.Invoke("Not Found", "Neither version of this video could be found.", "OK") ?? Task.CompletedTask);
            return;
        }

        var choice = await ActionSheetRequested("Save Video", "Cancel", options.Keys.ToArray());

        if (choice is null || !options.TryGetValue(choice, out var path))
            return;
        try
        {
            await _videoEditor.SaveVideo(path);
        }
        catch (OutOfSpaceException)
        {
            await (AlertRequested?.Invoke(
                "Not Enough Storage",
                "Your device is out of storage. Free up some space and try again.",
                "OK") ?? Task.CompletedTask);
        }

        await (AlertRequested?.Invoke("Success", "Video saved successfully!", "OK") ?? Task.CompletedTask);
    }
    [RelayCommand]
    private async Task SubmitSessionAsync()
    {
        foreach (var liftVideo in LiftVideos)
            await _liftService.UpdateLift(liftVideo.Lift);
    }

    [RelayCommand]
    private async Task UploadSessionAsync()
    {
        IsProcessing = true;
        Progress = 0;

        var sessionPath = Path.Combine(_sessionFolderPaths.Session, $"{_sessionId}.MOV");
        var thumbnailPath = await _videoEditor.ExtractThumbnail(_sessionFolderPaths.Session, _sessionFolderPaths.Thumbnails);

        if (thumbnailPath == null)
            throw new Exception("No thumbnail found");

        Progress = 0.1;

        await _uploadService.UploadVideo(_sessionId, sessionPath, thumbnailPath);

        Progress = 1;
        await (AlertRequested?.Invoke("Success", "Video uploaded successfully!", "OK") ?? Task.CompletedTask);
        IsProcessing = false;
    }

    [RelayCommand]
    private async Task ProcessSessionAsync()
    {
        IsProcessing = true;
        Progress = 0;

        var progress = new Progress<double>(value => Progress = value);

        try
        {
            DeviceDisplay.Current.KeepScreenOn = true;
            var fullVideoPath = Path.Combine(_sessionFolderPaths.Session, $"{_sessionId}.MOV");

            if (File.Exists(fullVideoPath))
            {
                NavigateToPlayerRequested?.Invoke(fullVideoPath);

                return;
            }

            await SubmitSessionAsync();

            var currentVideo = 0;
            var processedPaths = new List<string>();

            foreach (var liftVideo in LiftVideos)
            {
                currentVideo++;
                var processedPath = Path.Combine(_sessionFolderPaths.Processed, $"{liftVideo.Video.Id}.MOV");

                if (!File.Exists(processedPath))
                {
                    StatusText = $"Trimming video {currentVideo}/{LiftVideos.Count}...";
                    var videoProgress = new Progress<double>(value =>
                        Progress = (double)(currentVideo - 1) / LiftVideos.Count * 0.9
                                 + value * (0.9 / LiftVideos.Count));

                    await Task.Run(() => _videoEditor.ProcessVideo(
                        _sessionFolderPaths,
                        new OriginalVideoRequest
                        {
                            Id = liftVideo.Video.Id,
                            FilePath = liftVideo.VideoPath,
                            CompressedPath = liftVideo.CompressedPath,
                            LifterFilter = liftVideo.Lift.LifterFilter,
                            WeightKg = liftVideo.Lift.WeightKg,
                            LiftNumber = currentVideo
                        }, videoProgress));

                    liftVideo.IsProcessed = true;
                    await _videoService.UpdateOriginalVideo(liftVideo.Video);
                }

                processedPaths.Add(processedPath);
            }

            StatusText = "Creating Final Video...";
            await Task.Run(() => _videoEditor.MergeVideos(_sessionFolderPaths, _sessionId, processedPaths, progress));
            IsSessionProcessed = true;


            await (AlertRequested?.Invoke("Success", "Full video created successfully!", "OK") ?? Task.CompletedTask);

            NavigateToPlayerRequested?.Invoke(fullVideoPath);

        }
        catch (OutOfSpaceException)
        {
            await (AlertRequested?.Invoke(
                "Not Enough Storage",
                "Your device is out of storage. Free up some space and try again.",
                "OK") ?? Task.CompletedTask);
        }
        finally
        {
            IsProcessing = false;
            DeviceDisplay.Current.KeepScreenOn = false;
        }
    }

    
    [RelayCommand]
    private async Task DeleteSessionAsync()
    {
        bool confirm = await (ConfirmRequested?.Invoke(
            "Delete Session",
            "Are you sure you want to delete this session? This cannot be undone.",
            "Delete") ?? Task.FromResult(false));

        if (!confirm) return;

        Directory.Delete(_sessionFolderPaths.Session, recursive: true);
        await _sessionService.DeleteSession(_sessionId);
        NavigateBackRequested?.Invoke();
    }
    [RelayCommand]
    public async Task DeleteLiftVideoAsync(LiftVideoViewModel vm)
    {
        var fileName = $"{vm.Video.Id}.MOV";
        var trimmedPath = Path.Combine(_sessionFolderPaths.Processed, fileName);
        var originalPath = Path.Combine(_sessionFolderPaths.Original, fileName);

        if (!File.Exists(trimmedPath) || !File.Exists(originalPath))
        {
            var confirmed = await (ConfirmRequested?.Invoke(
                "Delete Video", "Are you sure you want to delete this video?", "Yes")
                ?? Task.FromResult(false));
            if (!confirmed)
                return;

            await DeleteAllAsync(vm);
            await (AlertRequested?.Invoke("Deleted", "Video deleted.", "OK") ?? Task.CompletedTask);
            return;
        }

        if (ActionSheetRequested is null)
            return;

        

        var choice = await ActionSheetRequested("Delete Video", "Cancel", ["Trimmed", "Original", "All"]);

        switch (choice)
        {
            case "Trimmed":
                File.Delete(trimmedPath);
                break;

            case "Original":
                File.Delete(originalPath);
                if (_sessionFolderPaths.Compressed is not null)
                    File.Delete(Path.Combine(_sessionFolderPaths.Compressed, $"compressed_{vm.Video.Id}.MOV"));
                break;

            case "All":
                var confirmed = await (ConfirmRequested?.Invoke(
                    "Delete All", "This permanently deletes the video and all of its files.", "Delete")
                    ?? Task.FromResult(false));
                if (!confirmed)
                    return;

                await DeleteAllAsync(vm);
                break;

            default:
                return;
        }

        await (AlertRequested?.Invoke("Deleted", "Video deleted.", "OK") ?? Task.CompletedTask);
    }

    private async Task DeleteAllAsync(LiftVideoViewModel vm)
    {
        var fileName = $"{vm.Video.Id}.MOV";

        await _videoService.DeleteVideo(vm.Video.Id);

        File.Delete(Path.Combine(_sessionFolderPaths.Processed, fileName));
        File.Delete(Path.Combine(_sessionFolderPaths.Original, fileName));
        File.Delete(Path.Combine(_sessionFolderPaths.Thumbnails, $"{vm.Video.Id}.png"));
        if (_sessionFolderPaths.Compressed is not null)
            File.Delete(Path.Combine(_sessionFolderPaths.Compressed, $"compressed_{vm.Video.Id}.MOV"));

        LiftVideos.Remove(vm);
    }
    [RelayCommand]
    private async Task SaveVideoAsync()
    {
        var fullVideoPath = Path.Combine(_sessionFolderPaths.Session, $"{_sessionId}.MOV");
        await _videoEditor.SaveVideo(fullVideoPath);
        await (AlertRequested?.Invoke("Success", "Video saved successfully!", "OK") ?? Task.CompletedTask);

    }
    [RelayCommand]
    private async Task PickVideosForSessionAsync()
    {
        try
        {
            var progress = new Progress<double>(value => Progress = value);

            var videos = await _picker.PickVideosAsync(
                onSelectionConfirmed: () => MainThread.BeginInvokeOnMainThread(() =>
                {
                    IsProcessing = true;
                    Progress = 0;
                    StatusText = "Loading from iCloud...";
                }),
                progress: progress);

            // Empty list means the user cancelled the picker.
            if (videos.Count > 0)
            {
                await AddVideosToSessionAsync(videos);
            }
        }
        catch (OutOfSpaceException)
        {
            await (AlertRequested?.Invoke(
                "Not Enough Storage",
                "Your device is out of storage. Free up some space and try again.",
                "OK") ?? Task.CompletedTask);
        }
        catch (Exception ex)
        {
            // The picker already reported this to Sentry.
            System.Diagnostics.Debug.WriteLine($"Pick error: {ex}");
            await (AlertRequested?.Invoke(
                "Couldn't Load Video",
                "The video couldn't be loaded. If it's stored in iCloud, check your connection and try again.",
                "OK") ?? Task.CompletedTask);
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private async Task CaptureVideoForSessionAsync()
    {
        try
        {
            DeviceDisplay.Current.KeepScreenOn = true;
            var video = await _picker.CaptureVideoAsync();
            if (video != null)
            {
                // A video that was just recorded was filmed "now".
                await AddVideosToSessionAsync(new List<PickedVideo>
        {
            new PickedVideo(video.FullPath, DateTime.Now)
        });
            }
        }
        catch (OutOfSpaceException)
        {
            await (AlertRequested?.Invoke(
                "Not Enough Storage",
                "Your device is out of storage. Free up some space and try again.",
                "OK") ?? Task.CompletedTask);
        }
        finally
        {
            DeviceDisplay.Current.KeepScreenOn = false;
        }
    }

    private async Task AddVideosToSessionAsync(List<PickedVideo> videos)
    {
        // Temp files that haven't been moved into the session folder yet.
        // Anything left here when we exit gets deleted.
        var pendingTempFiles = videos.Select(v => v.Path).ToList();

        // Files for the video currently being processed, so a mid-video failure can clean up.
        string? currentOriginalPath = null;
        string? currentCompressedPath = null;
        Guid? currentVideoId = null;

        try
        {
            if (videos == null || !videos.Any())
            {
                return;
            }

            DeviceDisplay.Current.KeepScreenOn = true;
            IsProcessing = true;
            Progress = 0;
            StatusText = "Adding Videos...";

            int totalVideos = videos.Count;
            int currentVideo = 0;

            foreach (var picked in videos)
            {
                currentVideo++;
                double rangeStart = (double)(currentVideo - 1) / totalVideos;
                double rangeEnd = (double)currentVideo / totalVideos;

                var videoProgress = new Progress<double>(value =>
                    Progress = rangeStart + value * (rangeEnd - rangeStart));
                SentrySdk.AddBreadcrumb($"Processing video {currentVideo}");

                var (user, session) = await _sessionService.GetSession(_sessionId);
                var video = await _videoService.CreateOriginalVideo(user, session, picked.CreatedTime);
                currentVideoId = video.Id;
                SentrySdk.AddBreadcrumb($"Video record created: {video.Id}");

                currentOriginalPath = Path.Combine(_sessionFolderPaths.Original, $"{video.Id}.MOV");
                currentCompressedPath = Path.Combine(_sessionFolderPaths.Compressed, $"compressed_{video.Id}.MOV");

                // Same volume, so this is a rename rather than a second full copy.
                File.Move(picked.Path, currentOriginalPath);
                pendingTempFiles.Remove(picked.Path);
                SentrySdk.AddBreadcrumb($"Moved video {currentVideo} into session");

                await _videoEditor.CompressVideo(currentOriginalPath, currentCompressedPath, videoProgress);
                SentrySdk.AddBreadcrumb($"Compression complete for video {currentVideo}");

                // This video is fully done.
                currentOriginalPath = null;
                currentCompressedPath = null;

            }

            await _videoEditor.ExtractThumbnails(_sessionFolderPaths.Original, _sessionFolderPaths.Thumbnails);

            IsProcessing = false;

            await (AlertRequested?.Invoke("Success", "New videos added!", "OK") ?? Task.CompletedTask);
            await LoadLiftVideos();
        }
        catch (Exception ex)
        {
            TryDeleteFile(currentOriginalPath);
            TryDeleteFile(currentCompressedPath);
            if (currentVideoId is Guid id)
                await _videoService.DeleteVideo(id);

            DeviceDisplay.Current.KeepScreenOn = false;

            var outOfSpace = ex is OutOfSpaceException;
            if (!outOfSpace)
                SentrySdk.CaptureException(ex);

            await (AlertRequested?.Invoke(
                outOfSpace ? "Not Enough Storage" : "Error",
                outOfSpace ? "Free up some space and try again." : ex.Message,
                "OK") ?? Task.CompletedTask);
        }
        finally
        {
            foreach (var path in pendingTempFiles)
            {
                TryDeleteFile(path);
            }

            var fullVideoPath = Path.Combine(_sessionFolderPaths.Session, $"{_sessionId}.MOV");
            if (File.Exists(fullVideoPath))
            {
                File.Delete(fullVideoPath);
            }
            IsSessionProcessed = false;
            IsProcessing = false;
            DeviceDisplay.Current.KeepScreenOn = false;
        }
    }

    private static void TryDeleteFile(string? path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            SentrySdk.AddBreadcrumb($"Failed to delete {path}: {ex.Message}");
        }
    }

    
}