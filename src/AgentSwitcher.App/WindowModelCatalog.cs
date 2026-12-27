using System.IO;
using System.Text.Json;

namespace AgentSwitcher.App;

internal sealed record ModelCatalog(DateTimeOffset UpdatedAt, IReadOnlyList<WindowModel> Models, string? RecommendedId)
{
    // Codex model/list has no pricing field. Rank known models by standard input/output
    // credits, then prefer the older generation. https://help.openai.com/en/articles/12642688
    internal static WindowModel? Recommend(IEnumerable<WindowModel> models)
    {
        static int Cost(string id) => id switch
        {
            "gpt-6-luna" => 1,
            "gpt-5.6-luna" => 2,
            "gpt-6.1-terra" => 3,
            "gpt-5.2" or "gpt-5.3-codex" => 4,
            "gpt-6-sol" or "gpt-6.1-sol" or "gpt-6.2-sol" => 5,
            "gpt-5.6-terra" => 6,
            "gpt-5.6-sol" => 7,
            "gpt-6.2-astra" or "gpt-6.3-astra" => 8,
            "gpt-6-astra" => 9,
            _ => int.MaxValue
        };
        return models.Where(m => Cost(m.Id) != int.MaxValue)
            .OrderBy(m => Cost(m.Id)).ThenBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();
    }
}

internal sealed class WindowModelCatalog(string root, TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);
    private readonly string _file = Path.Combine(root, "codex-window-catalog.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile ModelCatalog? _current;
    internal ModelCatalog? Current => _current;

    internal void Load()
    {
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<ModelCatalog>(File.ReadAllText(_file)) is { Models.Count: > 0 } saved &&
                saved.Models.All(m => m != null && !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Name)))
                _current = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal bool Fresh
    {
        get
        {
            if (_current is not { } cache) return false;
            var age = clock.GetUtcNow() - cache.UpdatedAt;
            return age >= TimeSpan.Zero && age < Lifetime;
        }
    }

    internal async Task<ModelCatalog> GetAsync(Func<CancellationToken, Task<IReadOnlyList<WindowModel>>> fetch,
        CancellationToken token, ModelCatalog? rejected = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Fresh && !ReferenceEquals(_current, rejected)) return _current!;
            var models = await fetch(token).ConfigureAwait(false);
            if (models.Count == 0) throw new InvalidDataException("Empty Codex model list");
            var snapshot = new ModelCatalog(clock.GetUtcNow(), models, ModelCatalog.Recommend(models)?.Id);
            _current = snapshot;
            try
            {
                File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(snapshot));
                File.Move(_file + ".tmp", _file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return snapshot;
        }
        finally { _gate.Release(); }
    }
}
