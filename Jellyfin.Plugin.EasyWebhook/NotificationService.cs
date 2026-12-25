using System.Globalization;
using System.Text;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EasyWebhook;

/// <summary>
/// Sammelt neue Items, wartet bis es ruhig wird und sendet dann je Serie genau eine Nachricht.
/// </summary>
public sealed class NotificationService : IHostedService, IDisposable
{
    private const int JellyfinPurple = 0xAA5CC3;

    private readonly ILibraryManager _library;
    private readonly DiscordClient _discord;
    private readonly ILogger<NotificationService> _log;
    private readonly object _lock = new();

    private Dictionary<Guid, SeriesBatch> _series = new();
    private List<Movie> _movies = new();

    /// <summary>
    /// Neue Folgen, nur als Id: Jellyfin 12 meldet sie, bevor Serie und Folgennummer eingetragen sind.
    /// Beides wird deshalb erst kurz vor dem Senden gelesen.
    /// </summary>
    private HashSet<Guid> _episodes = new();
    private Timer? _timer;

    public NotificationService(
        ILibraryManager library,
        IHttpClientFactory httpClientFactory,
        ILogger<NotificationService> log,
        ILoggerFactory loggerFactory)
    {
        _library = library;
        _log = log;
        _discord = new DiscordClient(httpClientFactory, loggerFactory.CreateLogger<DiscordClient>());
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded += OnItemAdded;
        var url = Plugin.Instance?.Configuration?.WebhookUrl;
        _log.LogInformation(
            "EasyWebhook: gestartet, wartet auf neue Medien (Webhook-URL {State})",
            string.IsNullOrWhiteSpace(url) ? "FEHLT" : "eingetragen");
        return Task.CompletedTask;
    }

    private bool _warnedNoUrl;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= OnItemAdded;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _library.ItemAdded -= OnItemAdded;
        _timer?.Dispose();
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config is null || string.IsNullOrWhiteSpace(config.WebhookUrl))
            {
                if (!_warnedNoUrl)
                {
                    _warnedNoUrl = true;
                    _log.LogWarning("EasyWebhook: neues Item erkannt, aber keine Webhook-URL eingetragen – nichts wird gesendet");
                }

                return;
            }

            var item = e.Item;
            if (item.LocationType == LocationType.Virtual)
            {
                return;
            }

            lock (_lock)
            {
                switch (item)
                {
                    case Series series:
                        GetBatch(series.Id).SeriesAdded = true;
                        break;
                    case Season season:
                        var seasonSeriesId = season.SeriesId != Guid.Empty ? season.SeriesId : season.FindSeriesId();
                        if (seasonSeriesId == Guid.Empty)
                        {
                            _log.LogWarning("EasyWebhook: Staffel '{Name}' übersprungen – gehört zu keiner Serie", season.Name);
                            return;
                        }

                        GetBatch(seasonSeriesId).NewSeasons.Add(season.IndexNumber ?? 0);
                        break;
                    case Episode episode:
                        _episodes.Add(episode.Id);
                        break;
                    case Movie movie when config.NotifyMovies:
                        _movies.Add(movie);
                        break;
                    default:
                        return;
                }

                var delay = TimeSpan.FromSeconds(Math.Clamp(config.QuietSeconds, 5, 3600));
                _log.LogInformation(
                    "EasyWebhook: neu erkannt: {Type} '{Name}' – gesendet wird, wenn {Seconds} s lang nichts mehr dazukommt",
                    item.GetType().Name,
                    item.Name,
                    (int)delay.TotalSeconds);
                if (_timer is null)
                {
                    _timer = new Timer(_ => _ = FlushAsync(), null, delay, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    _timer.Change(delay, Timeout.InfiniteTimeSpan);
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "EasyWebhook: Fehler beim Verarbeiten eines neuen Items");
        }
    }

    private SeriesBatch GetBatch(Guid seriesId)
    {
        if (!_series.TryGetValue(seriesId, out var batch))
        {
            batch = new SeriesBatch();
            _series[seriesId] = batch;
        }

        return batch;
    }

    private async Task FlushAsync()
    {
        try
        {
            await SendCollectedAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "EasyWebhook: Fehler beim Zusammenstellen der Nachrichten");
        }
    }

    private async Task SendCollectedAsync()
    {
        Dictionary<Guid, SeriesBatch> series;
        List<Movie> movies;
        HashSet<Guid> episodes;

        lock (_lock)
        {
            series = _series;
            movies = _movies;
            episodes = _episodes;
            _series = new Dictionary<Guid, SeriesBatch>();
            _movies = new List<Movie>();
            _episodes = new HashSet<Guid>();
        }

        var config = Plugin.Instance?.Configuration;
        if (config is null || string.IsNullOrWhiteSpace(config.WebhookUrl))
        {
            return;
        }

        var maxWait = TimeSpan.FromMinutes(Math.Clamp(config.MaxWaitMinutes, 0, 120));
        if (maxWait > TimeSpan.Zero)
        {
            await WaitForMetadataAsync(series, movies, episodes, maxWait).ConfigureAwait(false);
        }

        TakeLateEpisodesOfNewSeries(series, episodes);
        AssignEpisodes(series, episodes);

        _log.LogInformation("EasyWebhook: sende jetzt ({Series} Serie(n), {Movies} Film(e))", series.Count, movies.Count);

        foreach (var (seriesId, batch) in series)
        {
            try
            {
                var message = BuildSeriesMessage(seriesId, batch, config);
                if (message is null)
                {
                    _log.LogInformation("EasyWebhook: für Serie {Id} nichts zu melden (Serie nicht gefunden oder keine neuen Folgen)", seriesId);
                }
                else
                {
                    await _discord.SendAsync(config, message).ConfigureAwait(false);
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "EasyWebhook: Senden für Serie {Id} fehlgeschlagen", seriesId);
            }
        }

        foreach (var movie in movies)
        {
            try
            {
                await _discord.SendAsync(config, BuildMovieMessage(movie, config)).ConfigureAwait(false);
                await Task.Delay(1000).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "EasyWebhook: Senden für Film {Name} fehlgeschlagen", movie.Name);
            }
        }
    }

    /// <summary>
    /// Wartet (höchstens maxWait), bis neue Serien/Filme Cover und Handlung und neue Folgen Nummer und Titel haben.
    /// Jellyfin lädt beides erst nach dem Anlegen aus dem Internet.
    /// </summary>
    private async Task WaitForMetadataAsync(Dictionary<Guid, SeriesBatch> series, List<Movie> movies, HashSet<Guid> episodes, TimeSpan maxWait)
    {
        var started = DateTime.UtcNow;
        var announced = false;

        while (true)
        {
            var missing = series.Count(kv => kv.Value.SeriesAdded && _library.GetItemById(kv.Key) is BaseItem s && !HasMetadata(s))
                + movies.Count(m => _library.GetItemById(m.Id) is BaseItem b && !HasMetadata(b))
                + episodes.Count(id => _library.GetItemById(id) is Episode e && !IsReady(e));

            if (missing == 0)
            {
                return;
            }

            if (DateTime.UtcNow - started >= maxWait)
            {
                _log.LogWarning("EasyWebhook: {Missing} Titel haben nach {Minutes} min noch nicht alle Infos (Cover, Handlung, Folgennummer) – sende trotzdem", missing, (int)maxWait.TotalMinutes);
                return;
            }

            if (!announced)
            {
                announced = true;
                _log.LogInformation("EasyWebhook: warte auf Infos (Cover, Handlung, Folgennummer) von {Missing} Titel(n) (höchstens {Minutes} min)", missing, (int)maxWait.TotalMinutes);
            }

            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
    }

    private static bool HasMetadata(BaseItem item)
    {
        var poster = item.GetImagePath(ImageType.Primary, 0);
        return !string.IsNullOrWhiteSpace(item.Overview) && File.Exists(poster ?? string.Empty);
    }

    /// <summary>Folge fertig eingelesen: Nummer bekannt und Titel mindestens einmal abgefragt.</summary>
    private static bool IsReady(Episode episode) =>
        episode.IndexNumber.HasValue && episode.DateLastRefreshed > DateTime.MinValue;

    private static Guid SeriesIdOf(Episode episode) =>
        episode.SeriesId != Guid.Empty ? episode.SeriesId : episode.FindSeriesId();

    /// <summary>
    /// Folgen einer neuen Serie, die erst während des Wartens dazukamen, stecken schon in deren Nachricht
    /// (dort werden alle vorhandenen Folgen gezählt) und dürfen keine zweite auslösen.
    /// </summary>
    private void TakeLateEpisodesOfNewSeries(Dictionary<Guid, SeriesBatch> series, HashSet<Guid> episodes)
    {
        lock (_lock)
        {
            var late = _episodes
                .Where(id => _library.GetItemById(id) is Episode e
                    && series.TryGetValue(SeriesIdOf(e), out var batch)
                    && batch.SeriesAdded)
                .ToList();
            _episodes.ExceptWith(late);
            episodes.UnionWith(late);
        }
    }

    /// <summary>Ordnet die gesammelten Folgen ihren Serien zu. Übersprungenes steht mit Grund im Log.</summary>
    private void AssignEpisodes(Dictionary<Guid, SeriesBatch> series, HashSet<Guid> episodes)
    {
        foreach (var id in episodes)
        {
            if (_library.GetItemById(id) is not Episode episode)
            {
                _log.LogInformation("EasyWebhook: Folge {Id} übersprungen – inzwischen wieder entfernt", id);
                continue;
            }

            var seriesId = SeriesIdOf(episode);
            if (seriesId == Guid.Empty)
            {
                _log.LogWarning("EasyWebhook: Folge '{Name}' übersprungen – gehört zu keiner Serie ({Path})", episode.Name, episode.Path);
                continue;
            }

            if (!series.TryGetValue(seriesId, out var batch))
            {
                batch = new SeriesBatch();
                series[seriesId] = batch;
            }

            batch.AddEpisode(episode.ParentIndexNumber ?? 0, episode.IndexNumber, episode.Name);
        }
    }

    private DiscordMessage? BuildSeriesMessage(Guid seriesId, SeriesBatch batch, Configuration.PluginConfiguration config)
    {
        if (_library.GetItemById(seriesId) is not Series series)
        {
            return null;
        }

        var name = series.Name + (series.ProductionYear is int y ? $" ({y})" : string.Empty);
        var message = NewMessage(series, config);
        message.Title = name;

        var query = new InternalItemsQuery { AncestorIds = new[] { series.Id }, IsVirtualItem = false };

        if (batch.SeriesAdded)
        {
            query.IncludeItemTypes = new[] { BaseItemKind.Season };
            var seasonCount = _library.GetItemList(query).Count;
            query.IncludeItemTypes = new[] { BaseItemKind.Episode };
            var episodeCount = _library.GetItemList(query).Count;

            message.Author = "🆕 Neue Serie in der Bibliothek";
            message.Description = Shorten(series.Overview, config.MaxOverviewLength);
            message.Fields.Add(("📚 Staffeln", seasonCount.ToString(CultureInfo.InvariantCulture), true));
            message.Fields.Add(("🎞️ Folgen", episodeCount.ToString(CultureInfo.InvariantCulture), true));
            AddRatingAndGenres(message, series);
            return message;
        }

        var newSeasons = new SortedSet<int>(batch.NewSeasons);
        var episodes = batch.Episodes.OrderBy(kv => kv.Key).ToList();
        var episodeTotal = episodes.Sum(kv => kv.Value.Count);
        if (newSeasons.Count == 0 && episodeTotal == 0)
        {
            return null;
        }

        if (newSeasons.Count > 0)
        {
            message.Author = newSeasons.Count == 1 ? $"📀 Staffel {newSeasons.First()} wurde ergänzt" : $"📀 Staffeln {string.Join(", ", newSeasons)} wurden ergänzt";

            // Handlung der (neuesten) neuen Staffel, sonst die der Serie
            query.IncludeItemTypes = new[] { BaseItemKind.Season };
            var season = _library.GetItemList(query).OfType<Season>()
                .Where(x => x.IndexNumber is int n && newSeasons.Contains(n))
                .OrderByDescending(x => x.IndexNumber)
                .FirstOrDefault();
            message.Description = Shorten(season?.Overview, config.MaxOverviewLength) ?? Shorten(series.Overview, config.MaxOverviewLength);
            if (season is not null && File.Exists(season.GetImagePath(ImageType.Primary, 0) ?? string.Empty))
            {
                message.PosterPath = season.GetImagePath(ImageType.Primary, 0);
            }
        }
        else
        {
            message.Author = episodeTotal == 1 ? "▶️ Neue Folge" : $"▶️ {episodeTotal} neue Folgen";
            message.Description = episodeTotal <= 3
                ? DescribeEpisodes(episodes)
                : Shorten(series.Overview, config.MaxOverviewLength);
        }

        if (episodeTotal > 0)
        {
            message.Fields.Add(("🎞️ Folgen", episodeTotal <= 3 && newSeasons.Count == 0
                ? episodeTotal.ToString(CultureInfo.InvariantCulture)
                : DescribeEpisodes(episodes), episodeTotal <= 3));
        }

        AddRatingAndGenres(message, series);
        return message;
    }

    private DiscordMessage BuildMovieMessage(Movie movie, Configuration.PluginConfiguration config)
    {
        var message = NewMessage(movie, config);
        message.Author = "🎬 Neuer Film in der Bibliothek";
        message.Title = movie.Name + (movie.ProductionYear is int y ? $" ({y})" : string.Empty);
        message.Description = Shorten(movie.Overview, config.MaxOverviewLength);
        if (movie.RunTimeTicks is long ticks && ticks > 0)
        {
            var mins = (int)TimeSpan.FromTicks(ticks).TotalMinutes;
            message.Fields.Add(("⏱️ Laufzeit", $"{mins / 60} h {mins % 60:00} min", true));
        }

        AddRatingAndGenres(message, movie);
        return message;
    }

    /// <summary>Grundgerüst wie die Twitch-Benachrichtigungen: Farbe, Cover, Hintergrundbild, Fußzeile, Link-Knopf.</summary>
    private static DiscordMessage NewMessage(BaseItem item, Configuration.PluginConfiguration config)
    {
        var message = new DiscordMessage
        {
            Color = JellyfinPurple,
            PosterPath = item.GetImagePath(ImageType.Primary, 0),
            BackdropPath = item.GetImagePath(ImageType.Backdrop, 0),
            Footer = string.IsNullOrWhiteSpace(config.BotName) ? "Jellyfin" : $"Jellyfin · {config.BotName}",
            Timestamp = DateTime.UtcNow
        };

        if (!string.IsNullOrWhiteSpace(config.ServerUrl))
        {
            message.Url = config.ServerUrl.TrimEnd('/') + "/web/index.html#/details?id=" + item.Id.ToString("N", CultureInfo.InvariantCulture);
            message.ButtonLabel = "In Jellyfin ansehen";
        }

        return message;
    }

    private static void AddRatingAndGenres(DiscordMessage message, BaseItem item)
    {
        if (item.CommunityRating is float rating && rating > 0)
        {
            message.Fields.Add(("⭐ Bewertung", $"{rating.ToString("0.0", CultureInfo.InvariantCulture)} / 10", true));
        }

        if (item.Genres is { Length: > 0 })
        {
            message.Fields.Add(("🎭 Genre", string.Join(", ", item.Genres.Take(4)), true));
        }

        if (!string.IsNullOrWhiteSpace(item.OfficialRating))
        {
            message.Fields.Add(("🔞 FSK", item.OfficialRating!, true));
        }
    }

    private static string DescribeEpisodes(List<KeyValuePair<int, SortedDictionary<int, string>>> seasons)
    {
        var total = seasons.Sum(s => s.Value.Count);
        var sb = new StringBuilder();

        if (total <= 3)
        {
            foreach (var (season, episodes) in seasons)
            {
                foreach (var (number, name) in episodes)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"S{season:00}");
                    sb.Append(number < 0 ? "E??" : $"E{number:00}");
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        sb.Append(" – ").Append(name);
                    }

                    sb.Append('\n');
                }
            }

            return sb.ToString().TrimEnd();
        }

        foreach (var (season, episodes) in seasons)
        {
            sb.Append(CultureInfo.InvariantCulture, $"Staffel {season}: ")
              .Append(FormatRanges(episodes.Keys))
              .Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatRanges(IEnumerable<int> numbers)
    {
        var all = numbers.OrderBy(n => n).ToList();
        var list = all.Where(n => n >= 0).ToList();
        var parts = new List<string>();
        var i = 0;
        while (i < list.Count)
        {
            var start = list[i];
            var end = start;
            while (i + 1 < list.Count && list[i + 1] == end + 1)
            {
                i++;
                end = list[i];
            }

            parts.Add(start == end
                ? $"E{start:00}"
                : $"E{start:00}–E{end:00}");
            i++;
        }

        if (all.Count > list.Count)
        {
            parts.Add($"{all.Count - list.Count} ohne Nummer");
        }

        return string.Join(", ", parts);
    }

    private static string? Shorten(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        return text.Length <= max ? text : text[..max].TrimEnd() + "…";
    }

    private sealed class SeriesBatch
    {
        public bool SeriesAdded { get; set; }

        public SortedSet<int> NewSeasons { get; } = new();

        public SortedDictionary<int, SortedDictionary<int, string>> Episodes { get; } = new();

        /// <summary>Folgen ohne Nummer bekommen negative Schlüssel, damit sie sich nicht gegenseitig überschreiben.</summary>
        public void AddEpisode(int season, int? number, string? name)
        {
            if (!Episodes.TryGetValue(season, out var eps))
            {
                eps = new SortedDictionary<int, string>();
                Episodes[season] = eps;
            }

            eps[number ?? Math.Min(0, eps.Count == 0 ? 0 : eps.Keys.First()) - 1] = name ?? string.Empty;
        }
    }
}
