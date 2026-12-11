using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RocksmithToTabLib;

namespace RocksmithToTabGUI;

public class SongListItem : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public CatalogSongEntry Entry { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public string DisplayTitle => $"{Entry.Song.Artist} — {Entry.Song.Title}";

    public string DisplaySubtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Entry.Song.Album))
            {
                string alb = string.IsNullOrWhiteSpace(Entry.Song.Year)
                    ? Entry.Song.Album
                    : $"{Entry.Song.Album} ({Entry.Song.Year})";
                parts.Add(alb);
            }
            if (Entry.Song.Arrangements != null && Entry.Song.Arrangements.Count > 0)
            {
                parts.Add($"Arr: {string.Join(", ", Entry.Song.Arrangements)}");
            }
            parts.Add(Path.GetFileName(Entry.SourceFile));
            return string.Join("  •  ", parts);
        }
    }

    public SongListItem(CatalogSongEntry entry)
    {
        Entry = entry;
    }

    public event PropertyChangedEventHandler PropertyChanged;
}

public partial class MainWindow : Window
{
    private static readonly string[] FormatCodes = { "gp+a", "gp", "gp5", "gpx", "gpif" };

    private readonly List<SongListItem> _allSongs = new List<SongListItem>();
    private readonly ObservableCollection<SongListItem> _filteredSongs = new ObservableCollection<SongListItem>();
    private readonly HashSet<string> _loadedSourceFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly StringBuilder _logBuilder = new StringBuilder();
    private CancellationTokenSource _cts;
    private bool _isBusy;

    private TextBox searchBox;
    private ListBox songListBox;
    private Border emptyStatePanel;
    private TextBlock sourceSummaryLabel;
    private TextBlock selectionSummaryLabel;
    private ComboBox outputFormat;
    private TextBox outputFolder;
    private TextBox fileNameTemplate;
    private CheckBox arrLeadCheck;
    private CheckBox arrRhythmCheck;
    private CheckBox arrBassCheck;
    private CheckBox smoothTempoCheck;
    private CheckBox preserveRestsCheck;
    private CheckBox anchorFingeringCheck;
    private CheckBox splitArrangementsCheck;
    private CheckBox incrementalCheck;
    private TextBlock statusLabel;
    private ProgressBar progressBar;
    private Button convertButton;
    private Button cancelButton;
    private Button addFilesButton;
    private Button addFolderButton;
    private Button detectRocksmithButton;
    private Button clearSourcesButton;
    private Expander logExpander;
    private TextBox logOutput;

    public MainWindow()
    {
        InitializeComponent();

        searchBox = this.FindControl<TextBox>("SearchBox");
        songListBox = this.FindControl<ListBox>("SongListBox");
        emptyStatePanel = this.FindControl<Border>("EmptyStatePanel");
        sourceSummaryLabel = this.FindControl<TextBlock>("SourceSummaryLabel");
        selectionSummaryLabel = this.FindControl<TextBlock>("SelectionSummaryLabel");
        outputFormat = this.FindControl<ComboBox>("OutputFormat");
        outputFolder = this.FindControl<TextBox>("OutputFolder");
        fileNameTemplate = this.FindControl<TextBox>("FileNameTemplate");
        arrLeadCheck = this.FindControl<CheckBox>("ArrLeadCheck");
        arrRhythmCheck = this.FindControl<CheckBox>("ArrRhythmCheck");
        arrBassCheck = this.FindControl<CheckBox>("ArrBassCheck");
        smoothTempoCheck = this.FindControl<CheckBox>("SmoothTempoCheck");
        preserveRestsCheck = this.FindControl<CheckBox>("PreserveRestsCheck");
        anchorFingeringCheck = this.FindControl<CheckBox>("AnchorFingeringCheck");
        splitArrangementsCheck = this.FindControl<CheckBox>("SplitArrangementsCheck");
        incrementalCheck = this.FindControl<CheckBox>("IncrementalCheck");
        statusLabel = this.FindControl<TextBlock>("StatusLabel");
        progressBar = this.FindControl<ProgressBar>("ConversionProgressBar");
        convertButton = this.FindControl<Button>("ConvertButton");
        cancelButton = this.FindControl<Button>("CancelButton");
        addFilesButton = this.FindControl<Button>("AddFilesButton");
        addFolderButton = this.FindControl<Button>("AddFolderButton");
        detectRocksmithButton = this.FindControl<Button>("DetectRocksmithButton");
        clearSourcesButton = this.FindControl<Button>("ClearSourcesButton");
        logExpander = this.FindControl<Expander>("LogExpander");
        logOutput = this.FindControl<TextBox>("LogOutput");

        songListBox.ItemsSource = _filteredSongs;

        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        Opened += MainWindow_Opened;
        Closing += MainWindow_Closing;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void MainWindow_Opened(object sender, EventArgs e)
    {
        var settings = AppSettings.Load();
        outputFolder.Text = settings.OutputFolder;
        fileNameTemplate.Text = string.IsNullOrWhiteSpace(settings.FileNameTemplate)
            ? "{artist} - {title}"
            : settings.FileNameTemplate;
        outputFormat.SelectedIndex = Math.Clamp(settings.OutputFormat, 0, FormatCodes.Length - 1);
        incrementalCheck.IsChecked = settings.Incremental;
        smoothTempoCheck.IsChecked = settings.SmoothTempo;
        preserveRestsCheck.IsChecked = settings.PreserveRests;
        anchorFingeringCheck.IsChecked = settings.AnchorFingering;
        splitArrangementsCheck.IsChecked = settings.SplitArrangements;
        arrLeadCheck.IsChecked = settings.IncludeLead;
        arrRhythmCheck.IsChecked = settings.IncludeRhythm;
        arrBassCheck.IsChecked = settings.IncludeBass;

        if (string.IsNullOrWhiteSpace(outputFolder.Text))
        {
            var myDocuments = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            outputFolder.Text = Path.Combine(myDocuments, "RocksmithTabs");
        }
    }

    private void MainWindow_Closing(object sender, WindowClosingEventArgs e)
    {
        _cts?.Cancel();

        var settings = new AppSettings
        {
            OutputFolder = outputFolder.Text ?? string.Empty,
            FileNameTemplate = string.IsNullOrWhiteSpace(fileNameTemplate.Text) ? "{artist} - {title}" : fileNameTemplate.Text,
            OutputFormat = Math.Clamp(outputFormat.SelectedIndex, 0, FormatCodes.Length - 1),
            Incremental = incrementalCheck.IsChecked == true,
            SmoothTempo = smoothTempoCheck.IsChecked == true,
            PreserveRests = preserveRestsCheck.IsChecked == true,
            AnchorFingering = anchorFingeringCheck.IsChecked == true,
            SplitArrangements = splitArrangementsCheck.IsChecked == true,
            IncludeLead = arrLeadCheck.IsChecked == true,
            IncludeRhythm = arrRhythmCheck.IsChecked == true,
            IncludeBass = arrBassCheck.IsChecked == true
        };
        settings.Save();
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Formats.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_isBusy)
            return;

        var items = e.DataTransfer.TryGetFiles();
        if (items == null)
            return;

        var paths = new List<string>();
        foreach (var item in items)
        {
            var localPath = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
                paths.Add(localPath);
        }

        if (paths.Count > 0)
        {
            await LoadInputPathsAsync(paths);
        }
    }

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Rocksmith .psarc or .xml files",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Rocksmith Archives & Arrangements") { Patterns = new[] { "*.psarc", "*.xml" } },
                new FilePickerFileType("Rocksmith PSARC Archives") { Patterns = new[] { "*.psarc" } },
                new FilePickerFileType("Rocksmith XML Arrangements") { Patterns = new[] { "*.xml" } },
                FilePickerFileTypes.All
            }
        });

        var paths = files
            .Select(f => f.TryGetLocalPath() ?? f.Path.LocalPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        if (paths.Count > 0)
        {
            await LoadInputPathsAsync(paths);
        }
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select a folder containing Rocksmith .psarc files",
            AllowMultiple = false
        });

        var folder = folders.FirstOrDefault();
        if (folder != null)
        {
            string path = folder.TryGetLocalPath() ?? folder.Path.LocalPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                await LoadInputPathsAsync(new[] { path });
            }
        }
    }

    private async void DetectRocksmith_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        string rsPath = RocksmithLocator.Rocksmith2014Folder();
        if (string.IsNullOrWhiteSpace(rsPath) || !Directory.Exists(rsPath))
        {
            await DialogHelper.ShowMessageAsync(
                this,
                "Rocksmith 2014 Not Found",
                "Could not automatically locate a Rocksmith 2014 installation. Use 'Add Files...' or 'Add Folder...' to pick any .psarc file or DLC folder directly.");
            return;
        }

        var targets = new List<string>();
        string songsPsarc = Path.Combine(rsPath, "songs.psarc");
        if (File.Exists(songsPsarc))
            targets.Add(songsPsarc);
        string dlcDir = Path.Combine(rsPath, "dlc");
        if (Directory.Exists(dlcDir))
            targets.Add(dlcDir);

        if (targets.Count == 0)
            targets.Add(rsPath);

        await LoadInputPathsAsync(targets);
    }

    private void ClearSources_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        _allSongs.Clear();
        _filteredSongs.Clear();
        _loadedSourceFiles.Clear();
        UpdateSourceAndSelectionLabels();
    }

    private async Task LoadInputPathsAsync(IEnumerable<string> paths)
    {
        SetBusy(true, "Scanning files...");
        progressBar.IsIndeterminate = true;

        try
        {
            var resolved = await Task.Run(() =>
            {
                var allFiles = new List<string>();
                foreach (var p in paths)
                {
                    if (Directory.Exists(p))
                        allFiles.AddRange(ConversionService.ScanPsarcDirectory(p, recursive: true));
                    else if (File.Exists(p))
                        allFiles.Add(p);
                }
                return allFiles
                    .Where(f => !_loadedSourceFiles.Contains(f))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            });

            if (resolved.Count == 0)
            {
                statusLabel.Text = "No new .psarc or .xml files found.";
                return;
            }

            AppendLog($"Inspecting {resolved.Count} file(s)...");

            var inspected = await Task.Run(() =>
                ConversionService.InspectFiles(resolved, msg => Dispatcher.UIThread.Post(() => AppendLog(msg))));

            foreach (var f in resolved)
                _loadedSourceFiles.Add(f);

            foreach (var entry in inspected)
                _allSongs.Add(new SongListItem(entry));

            _allSongs.Sort((a, b) => string.Compare(a.DisplayTitle, b.DisplayTitle, StringComparison.OrdinalIgnoreCase));
            ApplyFilter();
            statusLabel.Text = $"Loaded {inspected.Count} song(s) from {resolved.Count} file(s).";
        }
        catch (Exception ex)
        {
            AppendLog($"Error scanning files: {ex.Message}");
            statusLabel.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            progressBar.IsIndeterminate = false;
            progressBar.Value = 0;
            SetBusy(false);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredSongs)
            item.IsSelected = true;
        UpdateSourceAndSelectionLabels();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredSongs)
            item.IsSelected = false;
        UpdateSourceAndSelectionLabels();
    }

    private void SongCheckBox_Click(object sender, RoutedEventArgs e)
    {
        UpdateSourceAndSelectionLabels();
    }

    private void ApplyFilter()
    {
        string query = (searchBox.Text ?? string.Empty).Trim();
        _filteredSongs.Clear();

        foreach (var item in _allSongs)
        {
            if (string.IsNullOrEmpty(query) ||
                item.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.DisplaySubtitle.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                _filteredSongs.Add(item);
            }
        }

        UpdateSourceAndSelectionLabels();
    }

    private void UpdateSourceAndSelectionLabels()
    {
        emptyStatePanel.IsVisible = _allSongs.Count == 0;
        int selectedCount = _allSongs.Count(s => s.IsSelected);
        selectionSummaryLabel.Text = _allSongs.Count == 0
            ? "No songs loaded yet."
            : $"{selectedCount} of {_allSongs.Count} song(s) selected ({_filteredSongs.Count} shown)";

        sourceSummaryLabel.Text = _loadedSourceFiles.Count == 0
            ? "Drop .psarc / .xml files or folders anywhere on this window"
            : $"{_loadedSourceFiles.Count} source file(s) loaded";
    }

    private async void OutputFolderSelect_Click(object sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select output folder for generated tabs",
            AllowMultiple = false
        });

        var selected = folders.FirstOrDefault();
        if (selected != null)
        {
            outputFolder.Text = selected.TryGetLocalPath() ?? selected.Path.LocalPath;
        }
    }

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        string dir = outputFolder.Text;
        if (string.IsNullOrWhiteSpace(dir))
            return;

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppendLog($"Could not open output folder: {ex.Message}");
        }
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var selectedItems = _allSongs.Where(s => s.IsSelected).ToList();
        if (selectedItems.Count == 0)
        {
            await DialogHelper.ShowMessageAsync(
                this,
                "Nothing Selected",
                "Add at least one .psarc or .xml file and check at least one song to convert.");
            return;
        }

        string outDir = outputFolder.Text;
        if (string.IsNullOrWhiteSpace(outDir))
        {
            await DialogHelper.ShowMessageAsync(this, "Missing Output Folder", "Please select an output folder.");
            return;
        }

        var selectedArrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (arrLeadCheck.IsChecked == true) selectedArrs.Add("lead");
        if (arrRhythmCheck.IsChecked == true)
        {
            selectedArrs.Add("rhythm");
            selectedArrs.Add("combo");
        }
        if (arrBassCheck.IsChecked == true) selectedArrs.Add("bass");

        if (selectedArrs.Count == 0)
        {
            await DialogHelper.ShowMessageAsync(this, "No Arrangements Selected", "Select at least one arrangement type (Lead, Rhythm, or Bass).");
            return;
        }

        bool allArrsChecked = arrLeadCheck.IsChecked == true && arrRhythmCheck.IsChecked == true && arrBassCheck.IsChecked == true;
        int formatIdx = Math.Clamp(outputFormat.SelectedIndex, 0, FormatCodes.Length - 1);
        string format = FormatCodes[formatIdx];

        var sourceFiles = selectedItems.Select(s => s.Entry.SourceFile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var selectedIds = new HashSet<string>(selectedItems.Select(s => s.Entry.Song.Identifier), StringComparer.OrdinalIgnoreCase);

        var request = new ExportRequest
        {
            InputPaths = sourceFiles,
            OutputDirectory = outDir,
            OutputFormat = format,
            FileNameFormat = string.IsNullOrWhiteSpace(fileNameTemplate.Text) ? "{artist} - {title}" : fileNameTemplate.Text,
            SplitArrangements = splitArrangementsCheck.IsChecked == true,
            Incremental = incrementalCheck.IsChecked == true,
            SelectedSongIds = selectedIds,
            SelectedArrangements = allArrsChecked ? null : selectedArrs,
            ConversionOptions = new ConversionOptions
            {
                SmoothTempo = smoothTempoCheck.IsChecked == true,
                PreserveRests = preserveRestsCheck.IsChecked == true,
                InferFingeringFromAnchors = anchorFingeringCheck.IsChecked == true
            }
        };

        _cts = new CancellationTokenSource();
        logExpander.IsExpanded = true;
        SetBusy(true, $"Converting {selectedItems.Count} song(s) to {format}...");
        progressBar.Maximum = Math.Max(1, sourceFiles.Count);
        progressBar.Value = 0;

        var progress = new Progress<ConversionProgress>(p =>
        {
            if (p.ArchiveCount > 0)
            {
                progressBar.Maximum = p.ArchiveCount;
                progressBar.Value = Math.Clamp(p.ArchiveIndex, 0, p.ArchiveCount);
            }
            if (!string.IsNullOrEmpty(p.CurrentLabel))
                statusLabel.Text = p.CurrentLabel;
            if (!string.IsNullOrEmpty(p.Message))
                AppendLog(p.Message);
        });

        try
        {
            var service = new ConversionService();
            var result = await Task.Run(() => service.Convert(request, progress, _cts.Token));

            if (result.Canceled)
            {
                statusLabel.Text = $"Canceled ({result.FilesWritten} file(s) written before cancel).";
                AppendLog("Conversion canceled by user.");
            }
            else
            {
                progressBar.Value = progressBar.Maximum;
                statusLabel.Text = $"Done! Wrote {result.FilesWritten} file(s) ({result.Errors} error(s)).";
                AppendLog($"Finished: {result.FilesWritten} file(s) written, {result.Errors} error(s).");
            }
        }
        catch (Exception ex)
        {
            statusLabel.Text = $"Conversion failed: {ex.Message}";
            AppendLog($"Fatal error: {ex}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null && !_cts.IsCancellationRequested)
        {
            statusLabel.Text = "Canceling...";
            cancelButton.IsEnabled = false;
            _cts.Cancel();
        }
    }

    private void SetBusy(bool busy, string status = null)
    {
        _isBusy = busy;
        convertButton.IsEnabled = !busy;
        addFilesButton.IsEnabled = !busy;
        addFolderButton.IsEnabled = !busy;
        detectRocksmithButton.IsEnabled = !busy;
        clearSourcesButton.IsEnabled = !busy;
        cancelButton.IsEnabled = busy && _cts != null;
        if (status != null)
            statusLabel.Text = status;
    }

    private void AppendLog(string line)
    {
        _logBuilder.AppendLine(line);
        if (_logBuilder.Length > 30000)
        {
            _logBuilder.Remove(0, _logBuilder.Length - 25000);
        }
        logOutput.Text = _logBuilder.ToString();
        logOutput.CaretIndex = logOutput.Text?.Length ?? 0;
    }
}
