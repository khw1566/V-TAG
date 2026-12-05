using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using VTag.Media;

namespace VTag.Desktop;

/// <summary>Turns a failure into a Korean cause and next step. The original wording stays available as detail,
/// so nothing needed for support is lost.</summary>
internal static class ErrorText
{
    private static readonly (string Marker, string Message)[] Known =
    [
        ("model has changed", "등록한 뒤 분석 모델 파일이 바뀌었습니다. 모델을 확인하고 분석을 새로 시작하세요."),
        ("tensors [1,3,H,W]", $"이 모델은 사용할 수 없습니다. {ModelShape.Requirement}"),
        ("one image input", $"이 모델은 사용할 수 없습니다. {ModelShape.Requirement}"),
        ("unexpected detection tensor", $"모델의 출력 형식이 다릅니다. {ModelShape.Requirement}"),
        ("CPU configuration", "작업에 분석 설정이 없습니다. 분석을 새로 시작하세요."),
        ("capture frame could not be decoded", "원본 영상에서 장면을 읽지 못했습니다. 영상 파일을 확인하고 작업을 재개하세요."),
        ("project database version", "이 프로젝트는 다른 버전에서 만들어졌습니다. 최신 V-TAG로 열어 주세요."),
        ("No recorded video remains", "선택한 기간에 분석할 녹화가 없습니다. 기간이나 제외 시간을 바꿔 주세요."),
        ("Period offsets", "같은 카메라의 기간 보정이 겹칩니다. 적용 기간을 바꿔 주세요."),
        ("Direct3D", "선택한 GPU를 사용할 수 없습니다. 작업을 CPU나 다른 GPU에 배정하세요."),
        ("paused or input-waiting job", "재개할 수 있는 상태의 작업이 아닙니다. 대기열의 상태를 확인하세요."),
        ("active job matches", "이미 끝났거나 없는 작업입니다. 대기열의 상태를 확인하세요."),
    ];

    /// <summary>One or two Korean sentences: what happened and what to do.</summary>
    internal static string Summary(Exception error)
    {
        if (Match(error.Message) is { } known)
            return known;
        // Messages written for the user already say what happened.
        if (IsKorean(error.Message))
            return error.Message;
        return error switch
        {
            MediaException media => Media(media.Error),
            FileNotFoundException or DirectoryNotFoundException =>
                "파일을 찾을 수 없습니다. 파일 위치를 확인하고 다시 시도하세요.",
            UnauthorizedAccessException => "파일에 접근할 권한이 없습니다. 권한을 확인하거나 다른 위치를 선택하세요.",
            IOException => "파일을 읽거나 쓰지 못했습니다. 다른 프로그램이 사용 중인지와 디스크 여유 공간을 확인하세요.",
            SqliteException => "분석 DB를 열거나 저장하지 못했습니다. 같은 프로젝트를 연 다른 창을 닫고 다시 시도하세요.",
            JsonException => "프로젝트 파일 내용을 읽을 수 없습니다. 파일이 손상되었는지 확인하세요.",
            OnnxRuntimeException => "분석 모델을 실행하지 못했습니다. 분석 시작 창의 고급 설정에서 모델과 입력 크기를 확인하세요.",
            _ => "작업을 처리하지 못했습니다. 다시 시도하고, 계속되면 아래 상세 내용을 확인하세요."
        };
    }

    /// <summary>The summary followed by the original message when it adds anything.</summary>
    internal static string Describe(Exception error) => WithDetail(Summary(error), error.Message);

    /// <summary>The same treatment for a failure stored as text, such as a job reason or a read problem.</summary>
    internal static string Describe(string message, string? fallback = null) => Match(message) is { } known
        ? WithDetail(known, message)
        : IsKorean(message) ? message
        : fallback is null ? $"상세: {message}" : WithDetail(fallback, message);

    private static string Media(MediaError error) => error switch
    {
        MediaError.InputUnavailable => "영상 파일에 접근할 수 없습니다. 파일 위치와 연결된 드라이브를 확인하세요.",
        MediaError.InputChanged => "등록한 뒤 영상 파일이 바뀌었습니다. 영상을 다시 등록하세요.",
        MediaError.ToolUnavailable => "FFmpeg를 실행할 수 없습니다. 프로그램 폴더의 FFmpeg 파일을 확인하세요.",
        MediaError.InvalidMedia => "영상 파일이 아니거나 손상되었습니다. 다른 파일을 선택하세요.",
        MediaError.UnsupportedStream => "지원하지 않는 영상 형식입니다. MP4(H.264) 등으로 변환해 등록하세요.",
        MediaError.DecodeFailed => "영상 장면을 읽지 못했습니다. 파일이 손상되었는지 확인하세요.",
        _ => "화면을 저장하지 못했습니다. 저장 위치와 여유 공간을 확인하세요."
    };

    private static string? Match(string message) => Known.FirstOrDefault(item =>
        message.Contains(item.Marker, StringComparison.OrdinalIgnoreCase)).Message;

    private static bool IsKorean(string message) => message.Any(letter => letter is >= '가' and <= '힣');

    private static string WithDetail(string summary, string detail) =>
        detail == summary || string.IsNullOrWhiteSpace(detail) ? summary : $"{summary}\n\n상세: {detail}";
}
