using System.Text.Json;

namespace LanFileServer;

/// <summary>仅 Id、Label 会返回给手机；文件位置、时间戳和流索引只在服务端使用。</summary>
internal sealed record MediaTrack(string Id, string Label)
{
    internal int Index { get; init; }
    internal string Codec { get; init; } = "";
    internal bool Bitmap => Codec is "hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle";
    internal bool Default { get; init; }
    internal FileInfo? Sidecar { get; init; }

    internal bool Current()
    {
        if (Sidecar == null)
        {
            return true;
        }
        try
        {
            var now = new FileInfo(FileAccessHelpers.SafePath(Sidecar.DirectoryName!, Sidecar.Name));
            return now.Exists && now.Length == Sidecar.Length && now.LastWriteTimeUtc == Sidecar.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>一次探测生成有序轨道表。字幕序号保留未支持的轨道位置，和 FFmpeg 的 0:s:N 一致。</summary>
internal sealed record MediaTracks(double Length, string Video, int Width, int Height, bool Yuv420,
    MediaTrack[] Audio, MediaTrack[] Subtitles, string Revision)
{
    internal const int CaptionLimit = 4 * 1024 * 1024;

    internal static MediaTracks Parse(FileInfo file, double length, JsonElement streams, CancellationToken cancel)
    {
        var audio = new List<MediaTrack>();
        var subtitles = new List<MediaTrack>();
        int subtitleIndex = 0;
        string video = "";
        int width = 0;
        int height = 0;
        bool yuv = false;
        foreach (var s in streams.EnumerateArray())
        {
            string Value(string key) => s.TryGetProperty(key, out var field) ? field.ToString() : "";
            bool Flag(string key) => s.TryGetProperty("disposition", out var d) &&
                d.TryGetProperty(key, out var field) && field.GetInt32() == 1;
            string Tag(string key) => s.TryGetProperty("tags", out var tags) && tags.TryGetProperty(key, out var field)
                ? new string(field.ToString().Where(c => !char.IsControl(c)).Take(60).ToArray()).Trim() : "";
            string codec = Value("codec_name");
            string Label(int number) => string.Join(" · ", new[] { (number + 1).ToString(), Tag("language"),
                Tag("title"), codec, Flag("default") ? "默认" : "" }.Where(t => t is not ("" or "und")));
            switch (Value("codec_type"))
            {
                case "video" when height == 0 && !Flag("attached_pic"):
                    video = codec;
                    width = s.GetProperty("width").GetInt32();
                    height = s.GetProperty("height").GetInt32();
                    yuv = Value("pix_fmt") == "yuv420p";
                    break;
                case "audio" when audio.Count < 32:
                    audio.Add(new(audio.Count.ToString(), Label(audio.Count))
                    {
                        Index = audio.Count,
                        Codec = codec,
                        Default = Flag("default")
                    });
                    break;
                case "subtitle":
                    int index = subtitleIndex++;
                    string? bitmap = codec switch
                    {
                        "hdmv_pgs_subtitle" => "PGS",
                        "dvd_subtitle" => "DVD",
                        "dvb_subtitle" => "DVB",
                        _ => null
                    };
                    if (subtitles.Count < 32 && (bitmap != null || codec is "subrip" or "ass" or "ssa" or "mov_text" or "text" or "webvtt"))
                    {
                        string label = bitmap == null ? Label(index) : $"图形 · {Label(index).Replace(codec, bitmap)}";
                        subtitles.Add(new($"s{index}", label) { Index = index, Codec = codec });
                    }
                    break;
            }
        }
        if (height == 0 && audio.Count == 0)
        {
            throw new IOException("没有可播放的音视频轨");
        }
        if (height == 0)
        {
            subtitles.Clear();
        }
        else
        {
            subtitles.AddRange(FindSidecars(file, cancel).OrderBy(t => t.Id).Take(32 - subtitles.Count));
        }
        string stamp = $"{file.FullName}:{file.Length}:{file.LastWriteTimeUtc.Ticks}:" +
            string.Join(",", subtitles.Select(t => t.Id));
        return new(length, video, width, height, yuv, audio.ToArray(), subtitles.ToArray(), SecurityHelpers.Sha256(stamp)[..32]);
    }

    private static IEnumerable<MediaTrack> FindSidecars(FileInfo file, CancellationToken cancel)
    {
        string prefix = Path.GetFileNameWithoutExtension(file.Name) + ".";
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        foreach (var candidate in file.Directory!.EnumerateFiles("*", options).Take(10000))
        {
            cancel.ThrowIfCancellationRequested();
            if (!candidate.Name.StartsWith(prefix, SharedRootSafety.Comparison) ||
                candidate.Length is <= 0 or > CaptionLimit || candidate.Name.Contains('\\'))
            {
                continue;
            }
            string format = candidate.Extension.ToLowerInvariant() switch
            {
                ".srt" => "srt",
                ".ass" or ".ssa" => "ass",
                ".vtt" => "webvtt",
                _ => ""
            };
            if (format == "")
            {
                continue;
            }
            var suffix = candidate.Name[prefix.Length..];
            if (suffix.Length > 60 || suffix.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            {
                continue;
            }
            string id = SecurityHelpers.Sha256($"{candidate.Name}:{candidate.Length}:{candidate.LastWriteTimeUtc.Ticks}");
            var track = new MediaTrack("f" + id[..24], "外挂 · " + suffix) { Sidecar = candidate, Codec = format };
            if (track.Current())
            {
                yield return track;
            }
        }
    }
}
