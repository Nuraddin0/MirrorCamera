namespace MirrorCamera.Core.Models;

/// <summary>
/// Verified ONNX segmentation model URLs, filenames, cache locations, and tensor names.
/// </summary>
public static class AiModelConstants
{
    public const string LocalAppDataModelsRelativeDir = @"MirrorCamera\Models";

    // Primary Temporal Video Matting Model (~14.28 MB)
    public const string RvmModelFileName = "rvm_mobilenetv3_fp32.onnx";
    public const string RvmModelDownloadUrl = "https://github.com/PeterL1n/RobustVideoMatting/releases/download/v1.0.0/rvm_mobilenetv3_fp32.onnx";
    public const long RvmModelExpectedBytes = 14_975_696L;
    public const string RvmModelSha256 = "88D4531297118F595BF2FD60F6F566AEC2E559393802D1F436C380F0CBBD2828";

    // RVM Input/Output Tensor Names
    public const string RvmInputSrc = "src";
    public const string RvmInputR1 = "r1i";
    public const string RvmInputR2 = "r2i";
    public const string RvmInputR3 = "r3i";
    public const string RvmInputR4 = "r4i";
    public const string RvmInputDownsampleRatio = "downsample_ratio";

    public const string RvmOutputFgr = "fgr";
    public const string RvmOutputPha = "pha";
    public const string RvmOutputR1 = "r1o";
    public const string RvmOutputR2 = "r2o";
    public const string RvmOutputR3 = "r3o";
    public const string RvmOutputR4 = "r4o";

    // Secondary Stateless Lightweight Model (~6.16 MB)
    public const string PpHumanSegFileName = "human_segmentation_pphumanseg_2023mar.onnx";
    public const string PpHumanSegDownloadUrl = "https://huggingface.co/opencv/human_segmentation_pphumanseg/resolve/main/human_segmentation_pphumanseg_2023mar.onnx";

    public static string GetDefaultUserModelsDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, LocalAppDataModelsRelativeDir);
    }
}
