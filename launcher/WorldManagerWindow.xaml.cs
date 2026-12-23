using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace RoomServerManager;

public partial class WorldManagerWindow : Window
{
    private readonly WorldManager _worldManager;
    private readonly bool _serverRunning;
    private readonly Action<string> _logCallback;

    public bool WorldsChanged { get; private set; }

    public WorldManagerWindow(WorldManager worldManager, bool serverRunning, Action<string> logCallback)
    {
        InitializeComponent();
        _worldManager = worldManager;
        _serverRunning = serverRunning;
        _logCallback = logCallback;

        if (_serverRunning)
        {
            RunningWarningBanner.Visibility = Visibility.Visible;
            SelectWorldBtn.IsEnabled = false;
            CreateWorldBtn.IsEnabled = false;
            ImportWorldBtn.IsEnabled = false;
            DeleteWorldBtn.IsEnabled = false;
            SaveWorldSettingsBtn.IsEnabled = false;
            BackupWorldBtn.IsEnabled = false;
            EditHardcoreCheck.IsEnabled = false;
            NewHardcoreCheck.IsEnabled = false;
        }

        LoadWorlds();
    }

    private void LoadWorlds(string? selectName = null)
    {
        List<WorldInfo> worlds = _worldManager.ListWorlds();
        WorldsListBox.ItemsSource = worlds;

        WorldInfo? toSelect = null;
        if (!string.IsNullOrEmpty(selectName))
        {
            toSelect = worlds.FirstOrDefault(w => w.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase));
        }
        toSelect ??= worlds.FirstOrDefault(w => w.IsActive) ?? worlds.FirstOrDefault();
        WorldsListBox.SelectedItem = toSelect;
        UpdateSelectionButtons();
    }

    private WorldInfo? SelectedWorld => WorldsListBox.SelectedItem as WorldInfo;

    private void WorldsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionButtons();
    }

    private void UpdateSelectionButtons()
    {
        WorldInfo? selected = SelectedWorld;
        bool hasSelection = selected != null;

        OpenFolderBtn.IsEnabled = hasSelection && Directory.Exists(selected!.FolderPath);
        if (_serverRunning) return;

        SelectWorldBtn.IsEnabled = hasSelection && !selected!.IsActive;
        BackupWorldBtn.IsEnabled = hasSelection && selected!.IsGenerated;
        DeleteWorldBtn.IsEnabled = hasSelection;
        SaveWorldSettingsBtn.IsEnabled = hasSelection;

        if (selected != null)
        {
            SelectComboByTag(EditGamemodeBox, selected.Meta.Gamemode);
            SelectComboByTag(EditDifficultyBox, selected.Meta.Difficulty);
            EditHardcoreCheck.IsChecked = selected.Meta.Hardcore;
            ApplyHardcoreLock(EditHardcoreCheck, EditGamemodeBox, EditDifficultyBox);
        }
    }

    private void ApplyHardcoreLock(CheckBox hardcoreCheck, ComboBox gamemodeBox, ComboBox difficultyBox)
    {
        bool hc = hardcoreCheck.IsChecked == true;
        if (hc)
        {
            SelectComboByTag(gamemodeBox, "survival");
            SelectComboByTag(difficultyBox, "hard");
        }
        gamemodeBox.IsEnabled = !_serverRunning && !hc;
        difficultyBox.IsEnabled = !_serverRunning && !hc;
    }

    private void EditHardcoreCheck_Changed(object sender, RoutedEventArgs e)
    {
        ApplyHardcoreLock(EditHardcoreCheck, EditGamemodeBox, EditDifficultyBox);
    }

    private void NewHardcoreCheck_Changed(object sender, RoutedEventArgs e)
    {
        ApplyHardcoreLock(NewHardcoreCheck, NewGamemodeBox, NewDifficultyBox);
    }

    private static string GetComboTag(ComboBox box, string fallback)
    {
        return (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        foreach (object item in box.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = cbi;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        LoadWorlds(SelectedWorld?.Name);
    }

    private void SelectWorldBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_serverRunning || SelectedWorld == null) return;
        try
        {
            string name = SelectedWorld.Name;
            _worldManager.SelectWorld(name);
            WorldsChanged = true;
            _logCallback($"활성 맵이 '{name}'(으)로 변경되었습니다. 서버를 시작하면 이 맵으로 열립니다.");
            LoadWorlds(name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "맵 선택 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveWorldSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_serverRunning || SelectedWorld == null) return;
        try
        {
            string name = SelectedWorld.Name;
            bool hardcore = EditHardcoreCheck.IsChecked == true;
            string gm = hardcore ? "survival" : GetComboTag(EditGamemodeBox, "survival");
            string diff = hardcore ? "hard" : GetComboTag(EditDifficultyBox, "easy");
            _worldManager.UpdateWorldSettings(name, gm, diff, hardcore);
            WorldsChanged = true;
            _logCallback($"맵 '{name}' 설정 저장 완료 ({(hardcore ? "하드코어 / 어려움 고정" : $"게임모드: {gm}, 난이도: {diff}")})");
            LoadWorlds(name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "설정 저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CreateWorldBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_serverRunning) return;
        string name = NewWorldNameBox.Text.Trim();
        if (!WorldManager.IsValidWorldName(name))
        {
            MessageBox.Show(this, "맵 이름은 영문, 숫자, 밑줄(_), 하이픈(-)만 1~32자로 입력해 주세요.\n예: survival_2, flat_build, my-world", "잘못된 맵 이름", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            bool hardcore = NewHardcoreCheck.IsChecked == true;
            var meta = new WorldMeta
            {
                Name = name,
                Seed = NewWorldSeedBox.Text.Trim(),
                LevelType = GetComboTag(NewWorldTypeBox, "normal"),
                Gamemode = hardcore ? "survival" : GetComboTag(NewGamemodeBox, "survival"),
                Difficulty = hardcore ? "hard" : GetComboTag(NewDifficultyBox, "easy"),
                Hardcore = hardcore
            };

            _worldManager.CreateWorld(meta, selectImmediately: true);
            WorldsChanged = true;
            NewWorldNameBox.Clear();
            NewWorldSeedBox.Clear();
            NewHardcoreCheck.IsChecked = false;
            _logCallback($"새 {(hardcore ? "하드코어 " : "")}맵 '{name}'을(를) 생성하고 선택했습니다. 이제 '서버 시작'을 누르면 새 월드가 생성됩니다!");
            LoadWorlds(name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "새 맵 생성 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ImportWorldBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_serverRunning) return;

        string defaultSaves = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ".minecraft",
            "saves");

        var dialog = new OpenFileDialog
        {
            Title = "가져올 맵 폴더 안의 level.dat 파일을 선택하세요",
            Filter = "마인크래프트 월드 (level.dat)|level.dat",
            CheckFileExists = true,
            InitialDirectory = Directory.Exists(defaultSaves) ? defaultSaves : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };

        if (dialog.ShowDialog(this) != true) return;

        string? sourceFolder = Path.GetDirectoryName(dialog.FileName);
        if (string.IsNullOrEmpty(sourceFolder)) return;

        string targetName = ImportWorldNameBox.Text.Trim();
        if (string.IsNullOrEmpty(targetName))
        {
            string rawFolderName = Path.GetFileName(sourceFolder);
            string sanitized = Regex.Replace(rawFolderName, @"[^a-zA-Z0-9_-]+", "_").Trim('_');
            if (string.IsNullOrEmpty(sanitized))
            {
                sanitized = $"imported_{DateTime.Now:MMdd_HHmm}";
            }
            if (sanitized.Length > 32) sanitized = sanitized[..32];
            targetName = sanitized;
            ImportWorldNameBox.Text = targetName;
        }

        if (!WorldManager.IsValidWorldName(targetName))
        {
            MessageBox.Show(this, "서버에 저장할 맵 이름은 영문, 숫자, 밑줄(_), 하이픈(-)만 1~32자로 입력해 주세요.", "잘못된 맵 이름", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ImportWorldBtn.IsEnabled = false;
        ImportWorldBtn.Content = "맵 복사 중...";
        try
        {
            bool hardcore = NewHardcoreCheck.IsChecked == true;
            string gm = hardcore ? "survival" : GetComboTag(NewGamemodeBox, "survival");
            string diff = hardcore ? "hard" : GetComboTag(NewDifficultyBox, "easy");
            await Task.Run(() => _worldManager.ImportWorld(sourceFolder, targetName, gm, diff, hardcore, selectImmediately: true));

            WorldsChanged = true;
            ImportWorldNameBox.Clear();
            _logCallback($"기존 맵을 '{targetName}'(으)로 가져와 선택했습니다!");
            LoadWorlds(targetName);
            MessageBox.Show(this, $"맵 '{targetName}'을(를) 성공적으로 가져오고 선택했습니다!\n메인 창에서 '서버 시작'을 누르면 이 맵으로 열립니다.", "맵 가져오기 완료", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"맵 가져오기 실패:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ImportWorldBtn.Content = "📂  기존 맵 폴더(level.dat) 선택해서 가져오기";
            ImportWorldBtn.IsEnabled = !_serverRunning;
        }
    }

    private async void BackupWorldBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_serverRunning || SelectedWorld == null) return;
        string name = SelectedWorld.Name;

        BackupWorldBtn.IsEnabled = false;
        BackupWorldBtn.Content = "백업 중...";
        try
        {
            string zipPath = await Task.Run(() => _worldManager.BackupWorld(name));
            _logCallback($"맵 '{name}' 백업 완료: {zipPath}");
            MessageBox.Show(this, $"백업이 완료되었습니다!\n저장 위치: {zipPath}", "백업 완료", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"백업 실패:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BackupWorldBtn.Content = "ZIP 백업";
            UpdateSelectionButtons();
        }
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedWorld == null || !Directory.Exists(SelectedWorld.FolderPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{SelectedWorld.FolderPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "폴더 열기 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DeleteWorldBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_serverRunning || SelectedWorld == null) return;
        string name = SelectedWorld.Name;

        var confirm = MessageBox.Show(
            this,
            $"정말로 맵 '{name}'을(를) 영구 삭제할까요?\n삭제한 월드는 복구할 수 없습니다. (필요하면 먼저 'ZIP 백업'을 해주세요)",
            "맵 영구 삭제 확인",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _worldManager.DeleteWorld(name);
            WorldsChanged = true;
            _logCallback($"맵 '{name}'을(를) 삭제했습니다.");
            LoadWorlds();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"삭제 실패:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
