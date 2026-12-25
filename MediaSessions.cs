using System.Collections.Concurrent;
using System.Text.Json;

namespace LanFileServer;

/// <summary>绑定配对凭据、目录、文件版本的短时会话。每次读取（包括命中缓存）都重新鉴权。</summary>
internal sealed class MediaSessions
{
    internal sealed record Settings(bool Enabled = true, string Engine = "auto", int Height = 1080);
    private const int SubtitleOffsetLimitMs = 30000;
    private sealed class Session(string owner, string client, string root, string path, FileInfo file, MediaPlan plan, string engine)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string Owner = owner;
        internal readonly string Client = client;
        internal readonly string Root = root;
        internal readonly string Path = path;
        internal readonly string FullPath = file.FullName;
        internal readonly long Size = file.Length;
        internal readonly DateTime Modified = file.LastWriteTimeUtc;
        internal readonly MediaPlan Plan = plan;
        internal readonly CancellationTokenSource Lifetime = new();
        internal long Last = Environment.TickCount64;
        internal string Engine = engine;
        internal string Encoder = "";
        internal string Status = "就绪";
        internal int Index;
        internal double Speed;
        internal long Bytes;
        internal readonly Queue<(int Index, byte[] Data)> Cache = new();
    }

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly SemaphoreSlim _slot = new(1);
    private readonly string _config = Path.Combine(AppPaths.ConfigDirectory, "media.json");
    private volatile Settings _settings;

    private MediaSessions()
    {
        try
        {
            _settings = File.Exists(_config)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_config)) ?? new(false)
                : new();
            if (!Valid(_settings))
            {
                _settings = new(false);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _settings = new(false);
        }
    }

    private static bool Valid(Settings value) => value.Height is 480 or 720 or 1080 &&
        value.Engine is "auto" or "cpu" or "nvidia" or "intel" or "amd";

    private void Stop(string id)
    {
        if (_sessions.TryRemove(id, out var session))
        {
            session.Lifetime.Cancel();
        }
    }

    private static string Owner(HttpRequest request) => SecurityHelpers.Sha256(SecurityHelpers.ExtractBearerToken(request));

    private static FileInfo? Resolve(ServerStore store, HttpRequest request, string rootId, string path)
    {
        var auth = store.Authenticate(request);
        var root = store.FindRoot(rootId);
        if (!auth.IsAuthenticated || !Permissions.CanRead(auth.Permission) || root == null ||
            !AccessPolicy.Effective(auth, root).Preview || SharedRootSafety.IsProtectedSharedRoot(root.PhysicalPath))
        {
            return null;
        }
        try
        {
            var file = new FileInfo(FileAccessHelpers.SafePath(root.PhysicalPath, path));
            return file.Exists && MediaTools.Accepts(file.FullName) ? file : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool Current(ServerStore store, HttpRequest request, Session session)
    {
        var file = Resolve(store, request, session.Root, session.Path);
        return !session.Lifetime.IsCancellationRequested && file != null &&
            file.FullName.Equals(session.FullPath, SharedRootSafety.Comparison) &&
            file.Length == session.Size && file.LastWriteTimeUtc == session.Modified && session.Plan.Subtitle?.Current() != false;
    }

    private static IResult Busy() => Results.StatusCode(429);

    private async Task<IResult> Start(ServerStore store, HttpRequest request, string rootId, string path, int height,
        bool force, int? audio, string? subtitle, string? revision, int subtitleOffsetMs = 0, bool inspect = false)
    {
        request.HttpContext.Response.Headers.CacheControl = "private, no-store";
        var auth = store.Authenticate(request);
        if (!auth.IsAuthenticated)
        {
            return Results.Unauthorized();
        }
        if (height is not (0 or 480 or 720 or 1080) || audio is < 0 or > 31 ||
            subtitleOffsetMs is < -SubtitleOffsetLimitMs or > SubtitleOffsetLimitMs ||
            (subtitleOffsetMs != 0 && string.IsNullOrEmpty(subtitle)) ||
            subtitle?.Length > 33 || (!string.IsNullOrEmpty(subtitle) && string.IsNullOrEmpty(revision)))
        {
            return Results.BadRequest();
        }
        var file = Resolve(store, request, rootId, path);
        if (file == null)
        {
            return Results.StatusCode(403);
        }
        var settings = _settings;
        if (!settings.Enabled || !MediaTools.Available)
        {
            return Results.StatusCode(503);
        }
        var cancel = request.HttpContext.RequestAborted;
        if (!await _slot.WaitAsync(1500, cancel))
        {
            return Busy();
        }
        try
        {
            string owner = Owner(request);
            if (!inspect && (_sessions.Count >= 8 || _sessions.Values.Count(s => s.Owner == owner) >= 3))
            {
                return Busy();
            }
            var tracks = await MediaTools.Inspect(file, cancel);
            if (inspect)
            {
                var latest = Resolve(store, request, rootId, path);
                if (latest == null || latest.FullName != file.FullName || latest.Length != file.Length ||
                    latest.LastWriteTimeUtc != file.LastWriteTimeUtc || settings != _settings)
                {
                    return Results.StatusCode(409);
                }
                return Results.Ok(new { tracks.Revision, tracks.Audio, tracks.Subtitles, subtitleOffsetLimitMs = SubtitleOffsetLimitMs });
            }
            if (revision != null && revision != tracks.Revision)
            {
                return Results.StatusCode(409);
            }
            int selected = audio ?? tracks.Audio.FirstOrDefault(t => t.Default)?.Index ?? 0;
            var caption = tracks.Subtitles.FirstOrDefault(t => t.Id == subtitle);
            if (selected >= Math.Max(1, tracks.Audio.Length) || (!string.IsNullOrEmpty(subtitle) && caption == null))
            {
                return Results.BadRequest();
            }
            var plan = await MediaTools.Plan(file.FullName, tracks,
                height == 0 ? settings.Height : Math.Min(height, settings.Height), selected, force, caption, cancel, subtitleOffsetMs);
            var session = new Session(owner, auth.ActorName, rootId, path, file, plan, settings.Engine);
            if (!Current(store, request, session) || settings != _settings)
            {
                return Results.StatusCode(409);
            }
            _sessions[session.Id] = session;
            return Results.Ok(new { session.Id, plan.Mode, plan.Height, plan.Audio, subtitle = caption?.Id ?? "", subtitleOffsetMs, duration = plan.Points[^1] });
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or
            InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return Results.UnprocessableEntity("无法读取媒体轨道或启动转换工具");
        }
        finally
        {
            _slot.Release();
        }
    }

    private async Task<IResult> Read(ServerStore store, HttpRequest request, string id, int? index)
    {
        request.HttpContext.Response.Headers.CacheControl = "private, no-store";
        if (!store.Authenticate(request).IsAuthenticated)
        {
            return Results.Unauthorized();
        }
        if (!_sessions.TryGetValue(id, out var s) || s.Owner != Owner(request))
        {
            return Results.NotFound();
        }
        if (!Current(store, request, s) || !_settings.Enabled)
        {
            Stop(id);
            return Results.StatusCode(403);
        }
        Interlocked.Exchange(ref s.Last, Environment.TickCount64);
        if (index == null)
        {
            return Results.Text(s.Plan.Playlist(), "application/vnd.apple.mpegurl");
        }
        if (index < 0 || index >= s.Plan.Points.Length - 1)
        {
            return Results.NotFound();
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(s.Lifetime.Token, request.HttpContext.RequestAborted);
        bool acquired = false;
        try
        {
            acquired = await _slot.WaitAsync(18000, linked.Token);
            if (!acquired)
            {
                return Busy();
            }
            if (!Current(store, request, s))
            {
                return Results.StatusCode(403);
            }
            s.Index = index.Value;
            var cached = s.Cache.FirstOrDefault(item => item.Index == index);
            if (cached.Data != null)
            {
                return Results.Bytes(cached.Data, "video/mp2t");
            }
            s.Status = "转换中";
            long started = Environment.TickCount64;
            var (data, encoder) = await MediaTools.Segment(s.FullPath, s.Plan, index.Value, s.Engine, linked.Token);
            if (!Current(store, request, s))
            {
                Stop(id);
                return Results.StatusCode(403);
            }
            s.Speed = Math.Round((s.Plan.Points[s.Index + 1] - s.Plan.Points[s.Index]) * 1000 / Math.Max(1, Environment.TickCount64 - started), 2);
            s.Encoder = encoder;
            if (encoder == "libx264")
            {
                s.Engine = "cpu";
            }
            else if (encoder == "h264_nvenc")
            {
                s.Engine = "nvenc-only";
            }
            while (s.Cache.Count >= 3 || s.Bytes + data.Length > 32 * 1024 * 1024)
            {
                s.Bytes -= s.Cache.Dequeue().Data.Length;
            }
            s.Cache.Enqueue((index.Value, data));
            s.Bytes += data.Length;
            s.Status = "已发送";
            return Results.Bytes(data, "video/mp2t");
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(410);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            s.Status = "转换失败";
            return Results.UnprocessableEntity("无法转换此分段");
        }
        finally
        {
            if (acquired)
            {
                _slot.Release();
            }
        }
    }

    internal static void Map(WebApplication app, ServerStore store)
    {
        var media = new MediaSessions();
        var sweep = new System.Threading.Timer(_ =>
        {
            foreach (var entry in media._sessions)
            {
                if (Environment.TickCount64 - Interlocked.Read(ref entry.Value.Last) >= 180000)
                {
                    media.Stop(entry.Key);
                }
            }
        }, null, 15000, 15000);
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            sweep.Dispose();
            foreach (string id in media._sessions.Keys)
            {
                media.Stop(id);
            }
        });
        var routes = app.MapGroup("/api/media").RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);
        routes.MapGet("/tracks", (HttpRequest req, string rootId, string path) =>
            media.Start(store, req, rootId, path, 0, false, null, null, null, inspect: true));
        routes.MapPost("/start", (HttpRequest req, string rootId, string path, int? height, bool? force, int? audio,
            string? subtitle, string? revision, int? subtitleOffsetMs) =>
            media.Start(store, req, rootId, path, height ?? 0, force ?? false, audio, subtitle, revision, subtitleOffsetMs ?? 0));
        routes.MapGet("/{id}/index.m3u8", (HttpRequest req, string id) => media.Read(store, req, id, null));
        routes.MapGet("/{id}/{index:int}.ts", (HttpRequest req, string id, int index) => media.Read(store, req, id, index));
        routes.MapDelete("/{id}", (HttpRequest req, string id) =>
        {
            if (!store.Authenticate(req).IsAuthenticated)
            {
                return Results.Unauthorized();
            }
            if (media._sessions.TryGetValue(id, out var s) && s.Owner == Owner(req))
            {
                media.Stop(id);
            }
            return Results.NoContent();
        });
        var admin = app.MapGroup("/api/admin/media").RequireRateLimiting(DeploymentSecurity.AdminRatePolicy);
        admin.MapGet("", (HttpRequest req) => store.Authenticate(req).IsAdmin
            ? Results.Ok(new
            {
                available = MediaTools.Available,
                settings = media._settings,
                sessions = media._sessions.Values.Select(s => new
                {
                    s.Id,
                    s.Client,
                    name = Path.GetFileName(s.FullPath),
                    s.Plan.Mode,
                    s.Plan.Codec,
                    audio = s.Plan.Audio + 1,
                    subtitle = s.Plan.Subtitle?.Label,
                    s.Plan.SubtitleOffsetMs,
                    s.Encoder,
                    s.Speed,
                    s.Bytes,
                    s.Status,
                    part = s.Index + 1,
                    total = s.Plan.Points.Length - 1
                })
            }) : Results.Unauthorized());
        admin.MapPut("", (HttpRequest req, Settings settings) =>
        {
            if (!store.Authenticate(req).IsAdmin)
            {
                return Results.Unauthorized();
            }
            if (!Valid(settings))
            {
                return Results.BadRequest();
            }
            lock (media)
            {
                File.WriteAllText(media._config + ".tmp", JsonSerializer.Serialize(settings));
                File.Move(media._config + ".tmp", media._config, true);
                media._settings = settings;
                foreach (string id in media._sessions.Keys)
                {
                    media.Stop(id);
                }
            }
            return Results.NoContent();
        });
        admin.MapDelete("/{id}", (HttpRequest req, string id) =>
        {
            if (!store.Authenticate(req).IsAdmin)
            {
                return Results.Unauthorized();
            }
            media.Stop(id);
            return Results.NoContent();
        });
    }
}
