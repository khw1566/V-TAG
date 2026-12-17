using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;

namespace VTag.Desktop;

public partial class MainWindow
{
    private static string ProjectTitle(string path)
    {
        string name = Path.GetFileName(path);
        if (name.Equals("recordings.json", StringComparison.OrdinalIgnoreCase))
            return "영상 프로젝트";
        return name.EndsWith(".vtag.json", StringComparison.OrdinalIgnoreCase)
            ? name[..^".vtag.json".Length] : Path.GetFileNameWithoutExtension(name);
    }

    private void ShowProjectMenu(object sender, RoutedEventArgs args)
    {
        if (importing || submittingJob || stopCamera is not null)
        {
            Status.Text = "작업 중";
            return;
        }

        var menu = new ContextMenu { PlacementTarget = ProjectButton, Placement = PlacementMode.Bottom };
        foreach (var (label, create, tip) in new[] { ("새 프로젝트", true, "새 영상 목록 파일을 만들고 전환합니다."),
            ("프로젝트 열기", false, "저장한 영상 목록 파일을 열어 전환합니다.") })
        {
            var item = new MenuItem { Header = label, ToolTip = tip };
            item.Click += (_, _) => ChooseProject(create);
            menu.Items.Add(item);
        }
        if (realProject is not null)
        {
            menu.Items.Add(new Separator());
            var captures = new MenuItem { Header = "캡처 관리",
                ToolTip = "분석이 저장한 사람·차량 캡처의 보관 기간을 정하고 지난 캡처를 파기합니다." };
            captures.Click += (_, _) => OpenCaptureRetention();
            menu.Items.Add(captures);
        }
        menu.IsOpen = true;
    }

    private void ChooseProject(bool create)
    {
        if (create)
        {
            var save = new SaveFileDialog { Filter = "V-TAG 프로젝트|*.vtag.json", DefaultExt = ".vtag.json",
                AddExtension = true, OverwritePrompt = false };
            if (save.ShowDialog(this) == true)
                SwitchProject(save.FileName, true);
        }
        else
        {
            var open = new OpenFileDialog { Filter = "V-TAG 프로젝트|*.vtag.json;recordings.json|JSON 파일|*.json",
                CheckFileExists = true };
            if (open.ShowDialog(this) == true)
                SwitchProject(open.FileName, false);
        }
    }

    private void SwitchProject(string path, bool create)
    {
        try
        {
            if (create && File.Exists(path))
                throw new IOException("같은 이름의 프로젝트가 이미 있습니다.");
            if (string.Equals(realProject?.CatalogPath, path, StringComparison.OrdinalIgnoreCase))
                return;
            var project = new RecordingProject(path);
            if (create)
                project.InitializeCatalog();

            var next = new MainWindow(project, project, project)
            {
                Width = Width, Height = Height, WindowState = WindowState,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = Left, Top = Top
            };
            next.Show();
            if (Application.Current.MainWindow == this)
                Application.Current.MainWindow = next;
            Close();
        }
        catch (Exception error) when (IsProjectError(error) || error is JsonException)
        {
            MessageBox.Show(this, ErrorText.Describe(error), "프로젝트 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ImportFolder(object sender, RoutedEventArgs args)
    {
        if (realProject is null || importing)
            return;
        var camera = selectedCamera;
        var folder = new OpenFolderDialog { Title = $"{camera.Name} 폴더 등록" };
        if (folder.ShowDialog(this) != true)
            return;

        try
        {
            var extensions = new HashSet<string>([".mp4", ".mov", ".m4v", ".mkv", ".webm", ".3gp", ".avi", ".ts"],
                StringComparer.OrdinalIgnoreCase);
            var paths = Directory.EnumerateFiles(folder.FolderName).Where(path => extensions.Contains(Path.GetExtension(path)))
                .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (paths.Length == 0)
            {
                MessageBox.Show(this, "선택한 폴더에 지원하는 영상이 없습니다.", "폴더 등록", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await ImportVideoFilesAsync(camera, paths);
        }
        catch (Exception error) when (IsProjectError(error))
        {
            MessageBox.Show(this, ErrorText.Describe(error), "등록 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
