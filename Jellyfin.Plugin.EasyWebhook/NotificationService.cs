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
    private const int ColorSeries = 0x5865F2;
    private const int ColorSeason = 0x00A4DC;
    private const int ColorEpisodes = 0x57F287;
    private const int ColorMovie = 0xFEE75C;

    private readonly ILibraryManager _library;
    private readonly DiscordClient _discord;
    private readonly ILogger<NotificationService> _log;
    private readonly object _lock = new();

    private Dictionary<Guid, SeriesBatch> _series = new();
    private List<Movie> _movies = new();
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
                    case Season season when season.SeriesId != Guid.Empty:
                        GetBatch(season.SeriesId).NewSeasons.Add(season.IndexNumber ?? 0);
                        break;
                    case Episode episode when episode.SeriesId != Guid.Empty:
                        GetBatch(episode.SeriesId).AddEpisode(
                            episode.ParentIndexNumber ?? 0,
                            episode.IndexNumber ?? 0,
                            episode.Name);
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
        Dictionary<Guid, SeriesBatch> series;
        List<Movie> movies;

        lock (_lock)
        {
            series = _series;
            movies = _movies;
            _series = new Dictionary<Guid, SeriesBatch>();
            _movies = new List<Movie>();
        }

        var config = Plugin.Instance?.Configuration;
        if (config is null || string.IsNullOrWhiteSpace(config.WebhookUrl))
        {
            return;
        }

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

    private DiscordMessage? BuildSeriesMessage(Guid seriesId, SeriesBatch batch, Configuration.PluginConfiguration config)
    {
        if (_library.GetItemById(seriesId) is not Series series)
        {
            return null;
        }

        var poster = series.GetImagePath(ImageType.Primary, 0);

        if (batch.SeriesAdded)
        {
            var query = new InternalItemsQuery
            {
                AncestorIds = new[] { series.Id },
                IsVirtualItem = false
            };

            query.IncludeItemTypes = new[] { BaseItemKind.Season };
            var seasonCount = _library.GetItemList(query).Count;
            query.IncludeItemTypes = new[] { BaseItemKind.Episode };
            var episodeCount = _library.GetItemList(query).Count;

            var message = new DiscordMessage
            {
                Title = $"Neue Serie: {series.Name}" + (series.ProductionYear is int y ? $" ({y})" : string.Empty),
                Description = Shorten(series.Overview, config.MaxOverviewLength),
                Color = ColorSeries,
                PosterPath = poster
            };

            message.Fields.Add(("Staffeln", seasonCount.ToString(CultureInfo.InvariantCulture), true));
            message.Fields.Add(("Folgen", episodeCount.ToString(CultureInfo.InvariantCulture), true));
            AddRatingAndGenres(message, series);
            return message;
        }

        // Neue Staffeln: nur Titel + Cover. Folgen dieser Staffeln werden nicht einzeln aufgelistet.
        var newSeasons = new SortedSet<int>(batch.NewSeasons);

        var remainingEpisodes = batch.Episodes
            .Where(kv => !newSeasons.Contains(kv.Key))
            .OrderBy(kv => kv.Key)
            .ToList();

        var result = new DiscordMessage { PosterPath = poster };

        if (newSeasons.Count > 0)
        {
            var seasonText = newSeasons.Count == 1
                ? $"Staffel {newSeasons.First()} wurde ergänzt"
                : $"Staffeln {string.Join(", ", newSeasons)} wurden ergänzt";
            result.Title = $"{series.Name}: {seasonText}";
            result.Color = ColorSeason;
        }
        else
        {
            result.Title = $"{series.Name}: neue Folgen";
            result.Color = ColorEpisodes;
        }

        if (remainingEpisodes.Count > 0)
        {
            result.Description = DescribeEpisodes(remainingEpisodes);
        }

        if (newSeasons.Count == 0 && remainingEpisodes.Count == 0)
        {
            return null;
        }

        return result;
    }

    private DiscordMessage BuildMovieMessage(Movie movie, Configuration.PluginConfiguration config)
    {
        var message = new DiscordMessage
        {
            Title = $"Neuer Film: {movie.Name}" + (movie.ProductionYear is int y ? $" ({y})" : string.Empty),
            Description = Shorten(movie.Overview, config.MaxOverviewLength),
            Color = ColorMovie,
            PosterPath = movie.GetImagePath(ImageType.Primary, 0)
        };

        AddRatingAndGenres(message, movie);
        return message;
    }

    private static void AddRatingAndGenres(DiscordMessage message, BaseItem item)
    {
        if (item.CommunityRating is float rating && rating > 0)
        {
            message.Fields.Add(("Bewertung", $"⭐ {rating.ToString("0.0", CultureInfo.InvariantCulture)}/10", true));
        }

        if (item.Genres is { Length: > 0 })
        {
            message.Fields.Add(("Genre", string.Join(", ", item.Genres.Take(5)), true));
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
                    sb.Append(CultureInfo.InvariantCulture, $"S{season:00}E{number:00}");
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
        var list = numbers.OrderBy(n => n).ToList();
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

        public void AddEpisode(int season, int number, string? name)
        {
            if (!Episodes.TryGetValue(season, out var eps))
            {
                eps = new SortedDictionary<int, string>();
                Episodes[season] = eps;
            }

            eps[number] = name ?? string.Empty;
        }
    }
}
