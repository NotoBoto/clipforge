using System.Text.RegularExpressions;
using TwitchDownloaderCore.Models;
using TwitchDownloaderCore.Tools;

namespace TwitchDownloaderCore.Extensions
{
    public static partial class M3U8Extensions
    {
        public static void SortStreamsByQuality(this M3U8 m3u8)
        {
            var streams = m3u8.Streams;
            if (streams.Length == 0)
            {
                return;
            }

            if (m3u8.Streams.Any(x => x.IsPlaylist))
            {
                Array.Sort(m3u8.Streams, new M3U8StreamQualityComparer());
            }
        }

        [GeneratedRegex("""\d{3,4}p\d{2,3}""")]
        private static partial Regex ResolutionFramerateRegex { get; }

        [GeneratedRegex("""[\dp]-portrait/""")]
        private static partial Regex PortraitPathRegex { get; }

        /// <returns>
        /// A <see cref="string"/> representing the <paramref name="stream"/>'s <see cref="M3U8.Stream.ExtStreamInfo.Resolution"/>
        /// and <see cref="M3U8.Stream.ExtStreamInfo.Framerate"/> in the format of "{resolution}p{framerate}" or <see langword="null"/>
        /// </returns>
        public static string GetResolutionFramerateString(this M3U8.Stream stream, bool appendSource = true)
        {
            var streamInfo = stream.StreamInfo;
            if (stream.IsAudioOnly())
            {
                return streamInfo.IvsName;
            }

            if (ResolutionFramerateRegex.IsMatch(streamInfo.StableVariantId))
            {
                return streamInfo.StableVariantId;
            }

            if (streamInfo.Resolution == default || streamInfo.Framerate == 0)
            {
                var urlId = stream.Path.GetNthOccurrence('/', ^2);
                if (ResolutionFramerateRegex.IsMatch(urlId))
                {
                    return appendSource && stream.IsSource()
                        ? $"{urlId} (Source)"
                        : urlId.ToString();
                }
            }

            var frameHeight = streamInfo.Resolution.Height;

            if (streamInfo.Framerate == 0)
            {
                return appendSource && stream.IsSource()
                    ? $"{frameHeight}p (Source)"
                    : $"{frameHeight}p";
            }

            // Some M3U8 responses have framerate values up to 2fps more/less than the typical framerate.
            var frameRate = (uint)(Math.Round(streamInfo.Framerate / 10) * 10);

            return appendSource && stream.IsSource()
                ? $"{frameHeight}p{frameRate} (Source)"
                : $"{frameHeight}p{frameRate}";
        }

        public static bool IsSource(this M3U8.Stream stream)
            => stream.Path.Contains("/chunked/", StringComparison.OrdinalIgnoreCase) ||
                stream.StreamInfo.IvsVariantSource.Contains("source", StringComparison.OrdinalIgnoreCase);

        public static bool IsAudioOnly(this M3U8.Stream stream)
            => stream.Path.Contains("/audio_only/", StringComparison.OrdinalIgnoreCase) ||
               stream.StreamInfo.StableVariantId.Contains("audio", StringComparison.OrdinalIgnoreCase) ||
               stream.StreamInfo.IvsName.Contains("audio", StringComparison.OrdinalIgnoreCase);

        public static VideoOrientation Orientation(this M3U8.Stream stream)
        {
            if (stream.IsAudioOnly())
                return VideoOrientation.None;

            if (stream.StreamInfo.IvsGroups.Contains("landscape", StringComparer.OrdinalIgnoreCase))
                return VideoOrientation.Landscape;

            if (stream.StreamInfo.IvsGroups.Contains("portrait", StringComparer.OrdinalIgnoreCase)
                || PortraitPathRegex.IsMatch(stream.Path)
                || stream.StreamInfo.StableVariantId.Contains("-portrait", StringComparison.OrdinalIgnoreCase))
                return VideoOrientation.Portrait;

            return stream.StreamInfo.StableVariantId.Length > 0
                ? VideoOrientation.Landscape
                : VideoOrientation.None;
        }
    }
}