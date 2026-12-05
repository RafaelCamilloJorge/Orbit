using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Config;
using TokenGauge.Providers;

namespace TokenGauge.ViewModels;

/// <summary>Current outside temperature, from Open-Meteo (free, no key, no sign-up).</summary>
public sealed class WeatherViewModel : Observable
{
    WeatherConfig _cfg = new();
    DateTime _lastRefresh = DateTime.MinValue;
    bool _refreshing;

    double? _temperature;
    public double? Temperature
    {
        get => _temperature;
        private set
        {
            if (!Set(ref _temperature, value)) return;
            Raise(nameof(HasWeather));
            Raise(nameof(ShortText));
            Raise(nameof(HeaderText));
            Raise(nameof(Tooltip));
        }
    }

    public bool HasWeather => _cfg.Enabled && _cfg.HasCity && _temperature != null;
    public string ShortText => _temperature is double t ? $"{Math.Round(t)}°" : "";
    public string HeaderText => _temperature is double t ? $"{_cfg.City}  {Math.Round(t)}°C" : "";
    public string Tooltip => _temperature is double t ? Loc.F("{0}: {1}°C agora", _cfg.City, t.ToString("0.#", CultureInfo.CurrentCulture)) : "";

    public void Configure(WeatherConfig cfg)
    {
        bool changed = cfg.Latitude != _cfg.Latitude || cfg.Longitude != _cfg.Longitude;
        _cfg = cfg;
        if (changed || !cfg.Enabled) { _lastRefresh = DateTime.MinValue; Temperature = null; }
        Raise(nameof(HasWeather));
        Raise(nameof(HeaderText));
        Raise(nameof(Tooltip));
    }

    /// <summary>Fake value, for --demo.</summary>
    public void SetDemo(double t) => Temperature = t;

    public async Task RefreshAsync(HttpClient http, TimeSpan maxAge)
    {
        if (!_cfg.Enabled || !_cfg.HasCity || _refreshing || DateTime.Now - _lastRefresh < maxAge) return;
        _refreshing = true;
        _lastRefresh = DateTime.Now;
        try
        {
            var url = string.Format(CultureInfo.InvariantCulture,
                "https://api.open-meteo.com/v1/forecast?latitude={0}&longitude={1}&current=temperature_2m&timezone=auto",
                _cfg.Latitude, _cfg.Longitude);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var text = await http.GetStringAsync(url, cts.Token);
            if (J.Num(J.At(JsonNode.Parse(text), "current.temperature_2m")) is double t) Temperature = t;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            // Keep the last value; try again next time.
        }
        finally
        {
            _refreshing = false;
        }
    }
}
