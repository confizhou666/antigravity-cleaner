using System.IO;
using System.Text;
using System.Text.Json;

namespace AntigravityCleaner.Ui;

public sealed class UiPrefs
{
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };
    private static readonly object SaveLock = new();
    private int _revision;

    public string? Language { get; set; }
    public int IdleDays { get; set; } = 7;
    public bool IsDarkTheme { get; set; } = false;
    public bool UseRecycleBin { get; set; } = true;
    public bool OptInExpanded { get; set; } = false;

    private static string GetPath(string selfDir) => Path.Combine(selfDir, "ui_prefs.json");

    public static UiPrefs Load(string selfDir)
    {
        try
        {
            string path = GetPath(selfDir);
            if (!File.Exists(path)) return new UiPrefs();
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<UiPrefs>(json) ?? new UiPrefs();
        }
        catch
        {
            return new UiPrefs();
        }
    }

    public void Save(string selfDir)
    {
        // A pending theme or idle-days write must not undo a later language switch.
        Interlocked.Increment(ref _revision);
        try
        {
            string path = GetPath(selfDir);
            string json = JsonSerializer.Serialize(this, WriteOpts);
            lock (SaveLock)
            {
                File.WriteAllText(path, json, Encoding.UTF8);
            }
        }
        catch
        {
            // Non-critical preference persistence
        }
    }

    /// <summary>
    /// Snapshots JSON on caller thread and writes off the UI thread so preference toggles never stall rendering.
    /// </summary>
    public void SaveAsync(string selfDir)
    {
        string path = GetPath(selfDir);
        string json;
        try
        {
            json = JsonSerializer.Serialize(this, WriteOpts);
        }
        catch
        {
            return;
        }

        int revision = Interlocked.Increment(ref _revision);
        _ = Task.Run(() =>
        {
            try
            {
                lock (SaveLock)
                {
                    if (revision == _revision) File.WriteAllText(path, json, Encoding.UTF8);
                }
            }
            catch
            {
                // Non-critical preference persistence
            }
        });
    }
}
