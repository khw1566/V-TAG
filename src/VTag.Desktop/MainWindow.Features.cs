using System.Windows;
using VTag.Media;

namespace VTag.Desktop;

public partial class MainWindow
{
    private async void EditFeatures(object sender, RoutedEventArgs args)
    {
        if (realProject is not { } project)
            return;
        var camera = selectedCamera;
        SetPlaying(false);
        EditFeaturesButton.IsEnabled = false;
        try
        {
            var frame = cameraTiles.FirstOrDefault(tile => tile.Camera == camera)?.CurrentFrame;
            if (frame?.Image is null)
            {
                var at = project.RecordingRanges(camera).OrderBy(range => range.Start).FirstOrDefault()?.Start;
                if (at is not { } time || project.Locate(camera, time) is not { } location)
                    return;
                frame = await Task.Run(async () =>
                {
                    await using var reader = new PlaybackReader(media, CancellationToken.None);
                    return await reader.ReadAsync(camera, location, time, transient: true);
                });
            }
            if (windowClosed)
                return;
            if (frame.Image is not { } image)
                throw new InvalidOperationException("편집에 사용할 영상 프레임을 열 수 없습니다.");
            var dialog = new AnalysisFeatureDialog(camera, image, project.FeaturesFor(camera)) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                project.SaveFeatures(camera, dialog.Features);
                RefreshViewport();
                Status.Text = "구역 저장됨";
                Status.ToolTip = "저장한 구역은 다음 분석 작업부터 적용합니다.";
            }
        }
        catch (Exception error) when (IsProjectError(error))
        {
            if (!windowClosed)
                MessageBox.Show(this, ErrorText.Describe(error), "구역 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EditFeaturesButton.IsEnabled = !windowClosed && project.HasRecording(selectedCamera);
        }
    }
}
