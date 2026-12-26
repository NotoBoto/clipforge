using System.Runtime.InteropServices;
using TwitchDownloaderCLI.Tools;
using TwitchDownloaderCore.Interfaces;

namespace TwitchDownloaderCLI.Modes
{
    internal static class FfmpegHandler
    {
        public static readonly string FfmpegExecutableName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffmpeg.exe" : "ffmpeg";

        public static void DetectFfmpeg(string ffmpegPath, ITaskLogger logger)
        {
            if (File.Exists(ffmpegPath) || File.Exists(FfmpegExecutableName) || PathUtils.ExistsOnPATH(FfmpegExecutableName))
            {
                return;
            }

            logger.LogError("Unable to find FFmpeg, exiting.");
            Environment.Exit(1);
        }
    }
}