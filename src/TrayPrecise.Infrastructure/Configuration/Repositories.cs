using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Models;

namespace TrayPrecise.Infrastructure.Configuration;

public sealed class JsonRuleRepository : IRuleRepository
{
    private readonly string _path;
    private readonly object _gate = new();
    private List<HideRule> _items;

    public JsonRuleRepository(string path)
    {
        _path = path;
        _items = JsonStore.Load<List<HideRule>>(path, new List<HideRule>());
    }

    public IReadOnlyList<HideRule> GetAll()
    {
        lock (_gate) return _items.ToList();
    }

    public HideRule? Get(string id)
    {
        lock (_gate) return _items.FirstOrDefault(r => r.Id == id);
    }

    public void Add(HideRule rule) => Update(rule);

    public void Update(HideRule rule)
    {
        lock (_gate)
        {
            var next = new List<HideRule>(_items);
            var index = next.FindIndex(r => r.Id == rule.Id);
            if (index < 0) next.Add(rule);
            else
            {
                var old = next[index];
                var changed = rule.Action != old.Action || rule.MatchMode != old.MatchMode ||
                    !rule.Conditions.SequenceEqual(old.Conditions);
                next[index] = rule with { Revision = changed ? old.Revision + 1 : old.Revision };
            }
            Commit(next);
        }
    }

    public void Remove(string id)
    {
        lock (_gate) Commit(_items.Where(r => r.Id != id).ToList());
    }

    private void Commit(List<HideRule> next)
    {
        JsonStore.Save(_path, next);
        _items = next;
    }
}

public sealed class JsonSettingsRepository : ISettingsRepository
{
    private readonly string _path;
    private readonly object _gate = new();
    private AppSettings _settings;

    public JsonSettingsRepository(string path)
    {
        _path = path;
        _settings = JsonStore.Load<AppSettings>(path, new AppSettings());
    }

    public AppSettings Get()
    {
        lock (_gate) return _settings with { Hotkeys = _settings.Hotkeys with { } };
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            _settings = settings.Validate();
            JsonStore.Save(_path, _settings);
        }
    }
}

public sealed class JsonActivityRepository : IActivityRepository
{
    private readonly string _path;
    private readonly object _gate = new();
    private List<ActivityEvent> _items;
    private const int MaxItems = 300;

    public JsonActivityRepository(string path)
    {
        _path = path;
        _items = JsonStore.Load<List<ActivityEvent>>(path, new List<ActivityEvent>());
    }

    public IReadOnlyList<ActivityEvent> GetAll(int limit = 200)
    {
        lock (_gate) return _items.Take(Math.Clamp(limit, 1, MaxItems)).ToList();
    }

    public void Append(ActivityEvent item)
    {
        lock (_gate)
        {
            _items.Insert(0, item);
            if (_items.Count > MaxItems) _items.RemoveRange(MaxItems, _items.Count - MaxItems);
            JsonStore.Save(_path, _items);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            JsonStore.Save(_path, _items);
        }
    }
}
