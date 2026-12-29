using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using DynamicIsland.Models;

namespace DynamicIsland.Services;

public sealed class TodoService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _todosPath;
    private readonly DispatcherTimer _reminderTimer;

    public ObservableCollection<TodoItem> Items { get; } = new();
    public int ActiveCount => Items.Count(t => !t.IsCompleted);

    public event EventHandler<TodoItem>? ReminderDue;
    public event EventHandler? ItemsChanged;

    public TodoService(string appDataFolder, Dispatcher dispatcher)
    {
        Directory.CreateDirectory(appDataFolder);
        _todosPath = Path.Combine(appDataFolder, "todos.json");
        Load();

        _reminderTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _reminderTimer.Tick += (_, _) => CheckReminders();
        _reminderTimer.Start();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_todosPath)) return;
            var json = File.ReadAllText(_todosPath);
            var list = JsonSerializer.Deserialize<List<TodoItem>>(json, JsonOptions);
            if (list is null) return;

            Items.Clear();
            foreach (var item in list.OrderBy(t => t.IsCompleted).ThenBy(t => t.ReminderAt ?? DateTime.MaxValue))
            {
                Items.Add(item);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load todos: {ex.Message}");
        }
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Items.ToList(), JsonOptions);
            File.WriteAllText(_todosPath, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save todos: {ex.Message}");
        }
        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    public TodoItem Add(string title, DateTime? reminderAt)
    {
        var item = new TodoItem
        {
            Title = title.Trim(),
            ReminderAt = reminderAt,
            ReminderFired = false,
            CreatedAt = DateTime.Now
        };
        Items.Insert(0, item);
        SortItems();
        Save();
        return item;
    }

    public void ToggleComplete(TodoItem item)
    {
        item.IsCompleted = !item.IsCompleted;
        if (item.IsCompleted)
        {
            item.ReminderFired = true;
        }
        SortItems();
        Save();
    }

    public void MarkDone(TodoItem item)
    {
        item.IsCompleted = true;
        item.ReminderFired = true;
        SortItems();
        Save();
    }

    public void Snooze(TodoItem item, TimeSpan duration)
    {
        item.IsCompleted = false;
        item.ReminderAt = DateTime.Now.Add(duration);
        item.ReminderFired = false;
        SortItems();
        Save();
    }

    public void Remove(TodoItem item)
    {
        Items.Remove(item);
        Save();
    }

    public void ClearCompleted()
    {
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].IsCompleted)
            {
                Items.RemoveAt(i);
            }
        }
        Save();
    }

    private void SortItems()
    {
        var sorted = Items
            .OrderBy(t => t.IsCompleted)
            .ThenBy(t => t.ReminderAt ?? DateTime.MaxValue)
            .ThenByDescending(t => t.CreatedAt)
            .ToList();

        for (int i = 0; i < sorted.Count; i++)
        {
            int currentIndex = Items.IndexOf(sorted[i]);
            if (currentIndex != i && currentIndex >= 0)
            {
                Items.Move(currentIndex, i);
            }
        }
    }

    private void CheckReminders()
    {
        var now = DateTime.Now;
        bool anyFired = false;

        foreach (var item in Items.ToList())
        {
            if (!item.IsCompleted && !item.ReminderFired && item.ReminderAt.HasValue && item.ReminderAt.Value <= now)
            {
                item.ReminderFired = true;
                anyFired = true;
                ReminderDue?.Invoke(this, item);
            }
        }

        if (anyFired)
        {
            Save();
        }
    }

    public void Dispose()
    {
        _reminderTimer.Stop();
    }
}
