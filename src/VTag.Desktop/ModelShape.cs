using System.IO;
using Microsoft.ML.OnnxRuntime;

namespace VTag.Desktop;

/// <summary>Reads only the declared tensor shapes of a model so the analysis dialog can fill in its input size.
/// No inference runs here. A dimension the model leaves open is reported as null.</summary>
internal sealed record ModelShape(int? Width, int? Height)
{
    internal const string Requirement = "입력 [1,3,H,W], 출력 [1,84,N] 형식의 객체 탐지 ONNX 모델을 선택하세요.";

    internal static ModelShape Read(string path)
    {
        using var session = new InferenceSession(path);
        if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
            throw new InvalidDataException(Requirement);
        var input = session.InputMetadata.Single().Value;
        var output = session.OutputMetadata.Single().Value;
        if (!input.IsTensor || input.ElementType != typeof(float) || input.Dimensions.Length != 4 ||
            input.Dimensions[1] is not (3 or <= 0) || !output.IsTensor || output.Dimensions.Length != 3 ||
            output.Dimensions[1] is not (84 or <= 0))
            throw new InvalidDataException(Requirement);
        int height = input.Dimensions[2], width = input.Dimensions[3];
        return new(width > 0 ? width : null, height > 0 ? height : null);
    }
}
