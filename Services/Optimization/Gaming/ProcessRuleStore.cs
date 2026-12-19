using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Tempo.Services.Optimization.Gaming
{
    /// <summary>User-scope rule store: atomic temp+replace,
    /// schema version, corrupt file quarantined not trusted.</summary>
    public sealed class ProcessRuleStore
    {
        private sealed record FileModel(int Schema,
            List<ProcessRule> Rules);

        private readonly string _path;

        public ProcessRuleStore(string? path = null)
        {
            _path = path ?? Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Tempo", "process-rules.json");
        }

        public IReadOnlyList<ProcessRule> Load()
        {
            try
            {
                if (!File.Exists(_path))
                    return Array.Empty<ProcessRule>();
                var model = JsonSerializer.Deserialize<FileModel>(
                    File.ReadAllText(_path));
                if (model == null || model.Schema != 1)
                    throw new InvalidDataException("schema");
                return model.Rules.Where(r => ProcessRule.TryCreate(
                        r.ExePath, r.Action, r.IsGame, out _, out _))
                    .ToList();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    if (File.Exists(_path))
                        File.Move(_path, _path + ".corrupt-"
                            + DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
                            overwrite: true);
                }
                catch (Exception inner) when (inner is not
                    OutOfMemoryException) { }
                return Array.Empty<ProcessRule>();
            }
        }

        public void Save(IReadOnlyList<ProcessRule> rules)
        {
            Directory.CreateDirectory(
                Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(
                new FileModel(1, rules.ToList())));
            File.Move(temp, _path, overwrite: true);
        }
    }

    public sealed class FileGamingJournalStore : IGamingJournalStore
    {
        private readonly string _path;

        public FileGamingJournalStore(string? path = null)
        {
            _path = path ?? Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Tempo", "gaming-session.json");
        }

        public void Save(GamingJournal journal)
        {
            Directory.CreateDirectory(
                Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            using (var stream = new FileStream(temp,
                       FileMode.Create, FileAccess.Write,
                       FileShare.None))
            {
                JsonSerializer.Serialize(stream, journal);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }

        public GamingJournal? Load()
        {
            try
            {
                if (!File.Exists(_path)) return null;
                return JsonSerializer.Deserialize<GamingJournal>(
                    File.ReadAllText(_path));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        public void Clear()
        {
            try { if (File.Exists(_path)) File.Delete(_path); }
            catch (Exception ex) when (ex is not
                OutOfMemoryException) { }
        }
    }
}
