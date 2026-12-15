using System.Net.Http.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using PackingApp.Core;
using PackingApp.Persistence;
using PackingApp.Shared;

namespace PackingApp.Desktop;

public partial class MainWindow : Window
{
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    private readonly PackingDbContext _db;
    private readonly RunStore _store;

    private readonly List<IslandState> _islands = new();
    private readonly List<string> _islandUrls = new();
    private readonly List<string> _urls = new();

    private bool _resumePending;
    private CancellationTokenSource? _cts;
    private PackingIndividual? _best;
    private IslandState? _localState;
    private List<Square>? _problem;
    private GaOptions? _options;
    private readonly List<double> _fitnessHistory = new();
    private readonly List<double> _bestGenerationHistory = new();
    private readonly List<double> _bestEverHistory = new();

    private readonly string _dbPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PackingIsland",
        "packing.db");

    public MainWindow()
    {
        InitializeComponent();

        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);

        var options = new DbContextOptionsBuilder<PackingDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;

        _db = new PackingDbContext(options);
        _db.Database.EnsureCreated();
        _store = new RunStore(_db);

        // Отслеживаем изменение списка серверов во время расчёта.
        ServersBox.PropertyChanged += ServersBox_PropertyChanged;
        FitnessCanvas.SizeChanged += (_, _) => DrawFitnessChart();

        Closed += (_, _) =>
        {
            _cts?.Cancel();
            _db.Dispose();
            _http.Dispose();
        };

        _ = RefreshSavedAsync();
    }

    private List<string> ReadUrls()
    {
        return (ServersBox.Text ?? "")
            .Split(
                new[] { '\r', '\n', ';' },
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries)
            .Select(x => x.Trim().TrimEnd('/'))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// </summary>
    private void ServersBox_PropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.TextProperty || _cts is null)
            return;

        if (ReadUrls().Count == 0)
        {
            StatusText.Text = "Список серверов пуст. Останавливаю расчёт.";
            _cts.Cancel();
        }
    }

    private async void CheckServers_Click(
        object? sender,
        RoutedEventArgs e)
    {
        await CheckServersAsync();
    }

    private async Task CheckServersAsync()
    {
        var addresses = ReadUrls();
        var online = new List<string>();

        foreach (var url in addresses)
        {
            try
            {
                using var response = await _http.GetAsync(
                    url + "/api/packing/ping");

                if (response.IsSuccessStatusCode)
                    online.Add(url);
            }
            catch
            {
                // Недоступный сервер пропускаем.
            }
        }

        ServersStatus.Text =
            $"Доступно серверов: {online.Count}/{addresses.Count}\n" +
            string.Join("\n", online);

        _urls.Clear();
        _urls.AddRange(online);
    }

    private async void Start_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (_cts is not null)
            return;

        await CheckServersAsync();

        if (_urls.Count == 0)
        {
            StatusText.Text =
                "Нет доступных серверов. Запусти хотя бы один ComputeService.";
            return;
        }

        try
        {
            int rounds = Int(RoundsBox, 30);
            int migration = Int(MigrationBox, 3);

            if (!_resumePending)
            {
                int n = Int(CountBox, 18);
                int pop = Int(PopulationBox, 60);
                int step = Int(StepBox, 20);

                var counts = CountsBox.Text!
                    .Split(',')
                    .Select(x => int.Parse(x.Trim()))
                    .ToArray();

                if (counts.Length != 3 ||
                    counts.Any(x => x < 0) ||
                    counts.Sum() != n)
                {
                    throw new ArgumentException(
                        "Сумма количеств квадратов должна совпадать с общим количеством.");
                }

                _problem = Enumerable.Range(0, counts[0])
                    .Select(_ => 1)
                    .Concat(Enumerable.Range(0, counts[1]).Select(_ => 2))
                    .Concat(Enumerable.Range(0, counts[2]).Select(_ => 3))
                    .Select((side, id) => new Square(id, side))
                    .ToList();

                _options = new GaOptions(pop, step, 0.2, 2);
                _best = null;
                _localState = null;
                _fitnessHistory.Clear();
                _bestGenerationHistory.Clear();
                _bestEverHistory.Clear();
                FitnessCanvas.Children.Clear();
            }

            if (_problem is null || _options is null)
                throw new InvalidOperationException(
                    "Нет загруженного состояния.");

            _islands.Clear();
            _islandUrls.Clear();

            _cts = new CancellationTokenSource();

            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;

            await RunDistributedAsync(
                rounds,
                migration,
                _cts.Token,
                _resumePending);

            _resumePending = false;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text =
                ReadUrls().Count == 0
                    ? "Все серверы удалены. Расчёт остановлен."
                    : "Расчёт остановлен пользователем. Лучшее решение сохранено.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка: " + ex.Message;
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;

            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
        }
    }

    private async Task RunDistributedAsync(
        int rounds,
        int migrationEvery,
        CancellationToken ct,
        bool resume)
    {
        // URL -> состояние соответствующего острова.
        var active = new Dictionary<string, IslandState>(
            StringComparer.OrdinalIgnoreCase);

        bool resumeAvailable = resume && _localState is not null;
        int completedRounds = 0;

        while (completedRounds < rounds)
        {
            ct.ThrowIfCancellationRequested();

            var desiredUrls = ReadUrls();

            if (desiredUrls.Count == 0)
            {
                _cts?.Cancel();
                ct.ThrowIfCancellationRequested();
            }

            var desiredSet = desiredUrls.ToHashSet(
                StringComparer.OrdinalIgnoreCase);

            foreach (var url in active.Keys.ToList())
            {
                if (!desiredSet.Contains(url))
                {
                    active.Remove(url);
                    Log($"Сервер удалён из расчёта: {url}");
                }
            }

            foreach (var url in desiredUrls)
            {
                ct.ThrowIfCancellationRequested();

                if (active.ContainsKey(url))
                    continue;

                if (resumeAvailable && _localState is not null)
                {
                    active[url] = _localState;
                    resumeAvailable = false;

                    Log($"Продолжаю сохранённый остров на {url}");
                    continue;
                }

                var state = await CreateIslandAsync(
                    url,
                    Environment.TickCount ^ completedRounds,
                    ct);

                if (state is not null)
                {
                    active[url] = state;
                    Log($"Подключён новый остров: {url}");
                }
            }

            if (active.Count == 0)
            {
                StatusText.Text =
                    "Нет работающих серверов. Проверяю доступность...";
                await Task.Delay(1000, ct);
                continue;
            }

            var snapshot = active.ToArray();

            var tasks = snapshot.Select(async pair =>
            {
                try
                {
                    var response = await StepOne(
                        pair.Key,
                        pair.Value,
                        ct);

                    return (
                        Url: pair.Key,
                        Response: (IslandResponse?)response,
                        Error: (string?)null
                    );
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (
                        Url: pair.Key,
                        Response: (IslandResponse?)null,
                        Error: (string?)ex.Message
                    );
                }
            });

            var results = await Task.WhenAll(tasks);

            ct.ThrowIfCancellationRequested();

            desiredSet = ReadUrls().ToHashSet(
                StringComparer.OrdinalIgnoreCase);

            var successful = new List<IslandResponse>();

            foreach (var result in results)
            {
                if (!desiredSet.Contains(result.Url))
                {
                    active.Remove(result.Url);
                    continue;
                }

                if (result.Response is null)
                {
                    active.Remove(result.Url);
                    Log(
                        $"Сервер {result.Url} недоступен: {result.Error}");
                    continue;
                }

                active[result.Url] = result.Response.State;
                successful.Add(result.Response);
            }

            if (successful.Count == 0)
            {
                if (active.Count == 0)
                {
                    StatusText.Text =
                        "Нет отвечающих серверов. Ожидаю восстановления...";
                    await Task.Delay(1000, ct);
                }

                continue;
            }

            var averageHistories = successful
                .Where(x => x.FitnessHistory is { Count: > 0 })
                .Select(x => x.FitnessHistory!)
                .ToList();

            var generationBestHistories = successful
                .Where(x => x.BestGenerationHistory is { Count: > 0 })
                .Select(x => x.BestGenerationHistory!)
                .ToList();

            var everBestHistories = successful
                .Where(x => x.BestEverHistory is { Count: > 0 })
                .Select(x => x.BestEverHistory!)
                .ToList();

            int historyLength = new[]
            {
                averageHistories.Count > 0 ? averageHistories.Max(h => h.Count) : 0,
                generationBestHistories.Count > 0 ? generationBestHistories.Max(h => h.Count) : 0,
                everBestHistories.Count > 0 ? everBestHistories.Max(h => h.Count) : 0
            }.Max();

            for (int i = 0; i < historyLength; i++)
            {
                if (i == 0 &&
                    (_fitnessHistory.Count > 0 ||
                     _bestGenerationHistory.Count > 0 ||
                     _bestEverHistory.Count > 0))
                {
                    continue;
                }

                var averageValues = averageHistories
                    .Where(h => i < h.Count)
                    .Select(h => h[i])
                    .ToList();

                var generationBestValues = generationBestHistories
                    .Where(h => i < h.Count)
                    .Select(h => h[i])
                    .ToList();

                var everBestValues = everBestHistories
                    .Where(h => i < h.Count)
                    .Select(h => h[i])
                    .ToList();

                if (averageValues.Count > 0)
                    _fitnessHistory.Add(averageValues.Average());

                if (generationBestValues.Count > 0)
                    _bestGenerationHistory.Add(generationBestValues.Min());

                if (everBestValues.Count > 0)
                {
                    double currentEverBest = everBestValues.Min();

                    if (_bestEverHistory.Count > 0)
                        currentEverBest = Math.Min(
                            currentEverBest,
                            _bestEverHistory[^1]);

                    _bestEverHistory.Add(currentEverBest);
                }
            }

            var roundBest = successful
                .Select(x => x.Best)
                .OrderBy(x => x, Comparer<PackingIndividual>.Create(
                    PackingMetrics.Compare))
                .First();

            if (_best is null ||
                PackingMetrics.Compare(roundBest, _best) < 0)
            {
                _best = roundBest.Clone();
            }

            if (averageHistories.Count == 0)
            {
                var populationAreas = successful
                    .Where(x => x.State?.Population is { Count: > 0 })
                    .SelectMany(x => x.State!.Population)
                    .Select(x => (double)x.Area)
                    .ToList();

                double average = populationAreas.Count > 0
                    ? populationAreas.Average()
                    : _best.Fitness;

                double bestGeneration = populationAreas.Count > 0
                    ? populationAreas.Min()
                    : _best.Fitness;

                _fitnessHistory.Add(average);
                _bestGenerationHistory.Add(bestGeneration);

                double bestEver = _best.Area;
                if (_bestEverHistory.Count > 0)
                    bestEver = Math.Min(bestEver, _bestEverHistory[^1]);

                _bestEverHistory.Add(bestEver);
            }

            if (migrationEvery > 0 &&
                (completedRounds + 1) % migrationEvery == 0 &&
                active.Count > 1)
            {
                var migrants = successful
                    .Select(x => x.Best)
                    .OrderBy(x => x, Comparer<PackingIndividual>.Create(
                        PackingMetrics.Compare))
                    .Take(Math.Min(2, successful.Count))
                    .Select(x => x.Clone())
                    .ToList();

                var migrationTasks = active.ToArray().Select(async pair =>
                {
                    try
                    {
                        var state = await MigrateOne(
                            pair.Key,
                            pair.Value,
                            migrants,
                            ct);

                        return (Url: pair.Key, State: (IslandState?)state);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log($"Ошибка миграции на {pair.Key}: {ex.Message}");
                        return (Url: pair.Key, State: (IslandState?)null);
                    }
                });

                var migrated = await Task.WhenAll(migrationTasks);

                foreach (var item in migrated)
                {
                    if (item.State is not null &&
                        ReadUrls().Contains(
                            item.Url,
                            StringComparer.OrdinalIgnoreCase))
                    {
                        active[item.Url] = item.State;
                    }
                }
            }

            ct.ThrowIfCancellationRequested();

            completedRounds++;

            _islands.Clear();
            _islandUrls.Clear();

            foreach (var pair in active)
            {
                _islandUrls.Add(pair.Key);
                _islands.Add(pair.Value);
            }

            int generation = active.Count > 0
                ? active.Values.Max(x => x.Generation)
                : 0;

            int islandCount = active.Count;
            int currentRound = completedRounds;
            int bestArea = _best?.Area ?? 0;

            Dispatcher.UIThread.Post(() =>
            {
                GenerationText.Text =
                    $"Раунд {currentRound}/{rounds}; поколение острова: {generation}";

                if (_best is not null)
                    DrawBest(_best);

                DrawFitnessChart();

                StatusText.Text =
                    $"Работают островов: {islandCount}; лучшее решение: {bestArea}";

                LogText.Text =
                    $"Миграция: каждые {migrationEvery} раунд(а). " +
                    $"Активных островов: {islandCount}. " +
                    $"Лучшее решение: {bestArea}.";
            });
        }

        if (active.Count > 0)
        {
            _localState = active.Values
                .OrderBy(x => x.Population.Min(p => p.Area))
                .First();
        }

        StatusText.Text += " Расчёт завершён.";
    }

    private async Task<IslandState?> CreateIslandAsync(
        string url,
        int seed,
        CancellationToken ct)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(
                url + "/api/island/create",
                new CreateIslandRequest(_problem!, _options!, seed),
                ct);

            response.EnsureSuccessStatusCode();

            var result = await response.Content
                .ReadFromJsonAsync<IslandResponse>(
                    cancellationToken: ct);

            return result?.State;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"Не удалось создать остров на {url}: {ex.Message}");
            return null;
        }
    }

    private async Task<IslandResponse> StepOne(
        string url,
        IslandState state,
        CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            url + "/api/island/step",
            new StepIslandRequest(state),
            ct);

        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadFromJsonAsync<IslandResponse>(
            cancellationToken: ct))!;
    }

    private async Task<IslandState> MigrateOne(
        string url,
        IslandState state,
        List<PackingIndividual> migrants,
        CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            url + "/api/island/migrate",
            new MigrateRequest(state, migrants),
            ct);

        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadFromJsonAsync<IslandResponse>(
            cancellationToken: ct))!.State;
    }

    private void DrawBest(PackingIndividual best)
    {
        PackingCanvas.Children.Clear();

        if (best.Squares.Count == 0)
            return;

        const double scale = 22;
        const double margin = 12;

        PackingCanvas.Width = Math.Max(
            700,
            best.Width * scale + 2 * margin);

        PackingCanvas.Height = Math.Max(
            600,
            best.Height * scale + 2 * margin);

        IBrush[] colors =
        {
            Brushes.LightSkyBlue,
            Brushes.LightGreen,
            Brushes.Salmon,
            Brushes.Plum,
            Brushes.Khaki,
            Brushes.LightPink
        };

        foreach (var square in best.Squares)
        {
            var rectangle = new Avalonia.Controls.Shapes.Rectangle
            {
                Width = square.Side * scale,
                Height = square.Side * scale,
                Fill = colors[square.Id % colors.Length],
                Stroke = Brushes.Black,
                StrokeThickness = 1
            };

            Canvas.SetLeft(
                rectangle,
                margin + square.X * scale);

            Canvas.SetTop(
                rectangle,
                margin + square.Y * scale);

            PackingCanvas.Children.Add(rectangle);

            var label = new TextBlock
            {
                Text = square.Side.ToString(),
                FontSize = 12,
                Foreground = Brushes.Black
            };

            Canvas.SetLeft(
                label,
                margin + (square.X + square.Side / 2.0) * scale - 4);

            Canvas.SetTop(
                label,
                margin + (square.Y + square.Side / 2.0) * scale - 8);

            PackingCanvas.Children.Add(label);
        }

        BestText.Text =
            $"Площадь ограничивающего прямоугольника: " +
            $"{best.Area} ({best.Width} × {best.Height})";
    }

    private void DrawFitnessChart()
    {
        if (FitnessCanvas is null)
            return;

        FitnessCanvas.Children.Clear();

        var series = new[]
        {
            _fitnessHistory,
            _bestGenerationHistory,
            _bestEverHistory
        };

        if (series.All(x => x.Count == 0))
            return;

        double width = FitnessCanvas.Bounds.Width;
        double height = FitnessCanvas.Bounds.Height;

        if (width < 180 || height < 65)
            return;

        const double left = 48;
        const double right = 12;
        const double top = 25;
        const double bottom = 22;

        double plotWidth = width - left - right;
        double plotHeight = height - top - bottom;

        var allValues = series
            .SelectMany(x => x)
            .ToList();

        if (allValues.Count == 0)
            return;

        double min = allValues.Min();
        double max = allValues.Max();

        if (Math.Abs(max - min) < 0.000001)
        {
            double padding = Math.Max(1.0, Math.Abs(max) * 0.05);
            min -= padding;
            max += padding;
        }

        int maxCount = Math.Max(1, series.Max(x => x.Count));

        double X(int index) => left +
            (maxCount <= 1 ? 0 : index * plotWidth / (maxCount - 1));

        double Y(double value) =>
            top + (max - value) / (max - min) * plotHeight;

        var colors = new IBrush[]
        {
            Brushes.DodgerBlue,
            Brushes.DarkOrange,
            Brushes.ForestGreen
        };

        var names = new[]
        {
            "Среднее",
            "Лучшее за поколение",
            "Глобальный рекорд"
        };

        // Легенда.
        double legendX = left;

        for (int i = 0; i < names.Length; i++)
        {
            var sample = new Avalonia.Controls.Shapes.Line
            {
                StartPoint = new Point(legendX, 10),
                EndPoint = new Point(legendX + 13, 10),
                Stroke = colors[i],
                StrokeThickness = 2.5
            };
            FitnessCanvas.Children.Add(sample);

            var legendText = new TextBlock
            {
                Text = names[i],
                FontSize = 9
            };
            Canvas.SetLeft(legendText, legendX + 16);
            Canvas.SetTop(legendText, 3);
            FitnessCanvas.Children.Add(legendText);

            legendX += i == 0 ? 85 : 130;
        }

        // Оси.
        FitnessCanvas.Children.Add(new Avalonia.Controls.Shapes.Line
        {
            StartPoint = new Point(left, top),
            EndPoint = new Point(left, top + plotHeight),
            Stroke = Brushes.Gray,
            StrokeThickness = 1
        });

        FitnessCanvas.Children.Add(new Avalonia.Controls.Shapes.Line
        {
            StartPoint = new Point(left, top + plotHeight),
            EndPoint = new Point(left + plotWidth, top + plotHeight),
            Stroke = Brushes.Gray,
            StrokeThickness = 1
        });

        // Сетка и подписи площади.
        for (int i = 0; i <= 3; i++)
        {
            double value = max - (max - min) * i / 3.0;
            double y = Y(value);

            FitnessCanvas.Children.Add(new Avalonia.Controls.Shapes.Line
            {
                StartPoint = new Point(left, y),
                EndPoint = new Point(left + plotWidth, y),
                Stroke = Brushes.LightGray,
                StrokeThickness = 1
            });

            var label = new TextBlock
            {
                Text = value.ToString("0.##"),
                FontSize = 9
            };

            Canvas.SetLeft(label, 1);
            Canvas.SetTop(label, y - 7);
            FitnessCanvas.Children.Add(label);
        }

        // Три линии графика и точки измерений.
        for (int seriesIndex = 0; seriesIndex < series.Length; seriesIndex++)
        {
            var values = series[seriesIndex];

            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0)
                {
                    FitnessCanvas.Children.Add(
                        new Avalonia.Controls.Shapes.Line
                        {
                            StartPoint = new Point(X(i - 1), Y(values[i - 1])),
                            EndPoint = new Point(X(i), Y(values[i])),
                            Stroke = colors[seriesIndex],
                            StrokeThickness = 2
                        });
                }

                var point = new Avalonia.Controls.Shapes.Ellipse
                {
                    Width = 5,
                    Height = 5,
                    Fill = colors[seriesIndex]
                };

                Canvas.SetLeft(point, X(i) - 2.5);
                Canvas.SetTop(point, Y(values[i]) - 2.5);
                FitnessCanvas.Children.Add(point);
            }
        }

        var firstLabel = new TextBlock
        {
            Text = "0",
            FontSize = 9
        };

        Canvas.SetLeft(firstLabel, left - 2);
        Canvas.SetTop(firstLabel, top + plotHeight + 3);
        FitnessCanvas.Children.Add(firstLabel);

        var lastLabel = new TextBlock
        {
            Text = maxCount.ToString(),
            FontSize = 9
        };

        Canvas.SetLeft(lastLabel, Math.Max(left, left + plotWidth - 24));
        Canvas.SetTop(lastLabel, top + plotHeight + 3);
        FitnessCanvas.Children.Add(lastLabel);
    }

    private void Log(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            LogText.Text += "\n" + message;
        });
    }

    private void Stop_Click(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_localState is null || _best is null)
                throw new InvalidOperationException(
                    "Сначала запусти расчёт хотя бы на один раунд.");

            await _store.SaveAsync(
                SaveNameBox.Text ?? "",
                _localState,
                _best);

            StatusText.Text = "Состояние сохранено в SQLite.";
            await RefreshSavedAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось сохранить: " + ex.Message;
        }
    }

    private async void RefreshSaved_Click(
        object? sender,
        RoutedEventArgs e)
    {
        await RefreshSavedAsync();
    }

    private async Task RefreshSavedAsync()
    {
        try
        {
            var names = await _store.ListAsync();
            SavedRunsBox.ItemsSource = names;

            if (names.Count > 0)
                SavedRunsBox.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            StatusText.Text = "База данных: " + ex.Message;
        }
    }

    private async void Load_Click(
        object? sender,
        RoutedEventArgs e)
    {
        try
        {
            var name = SavedRunsBox.SelectedItem as string;

            if (string.IsNullOrWhiteSpace(name))
                return;

            var loaded = await _store.LoadAsync(name);

            if (loaded is null)
                return;

            _localState = loaded.Value.State;
            _best = loaded.Value.Best;

            _fitnessHistory.Clear();
            _bestGenerationHistory.Clear();
            _bestEverHistory.Clear();

            if (_localState.Population.Count > 0)
            {
                _fitnessHistory.Add(
                    _localState.Population.Average(x => (double)x.Area));

                _bestGenerationHistory.Add(
                    _localState.Population.Min(x => (double)x.Area));
            }
            else
            {
                _fitnessHistory.Add(_best.Fitness);
                _bestGenerationHistory.Add(_best.Fitness);
            }

            _bestEverHistory.Add(_best.Area);

            DrawFitnessChart();

            _resumePending = true;
            _problem = _localState.Problem;
            _options = _localState.Options;

            DrawBest(_best);

            GenerationText.Text =
                $"Загружено поколение: {_localState.Generation}";

            StatusText.Text =
                "Состояние загружено. Нажми Старт, чтобы продолжить.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка загрузки: " + ex.Message;
        }
    }

    private static int Int(TextBox box, int fallback)
    {
        return int.TryParse(box.Text, out var value)
            ? value
            : fallback;
    }
}
