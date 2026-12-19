using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Cleaner
{
    /// <summary>Registry seam for privacy traces so tests use a fake
    /// store and never touch the real HKCU.</summary>
    public interface IPrivacyRegistryStore
    {
        IReadOnlyDictionary<string, string?> ReadAll(
            IReadOnlyList<string> valuePaths);
        void Write(string valuePath, string? value);
    }

    public sealed class WindowsPrivacyRegistryStore : IPrivacyRegistryStore
    {
        // valuePath = "subkey|valueName" under HKCU, or "subkey|*" for
        // every value in the subkey (serialized as JSON name->value).
        public IReadOnlyDictionary<string, string?> ReadAll(
            IReadOnlyList<string> valuePaths)
        {
            var result = new Dictionary<string, string?>();
            foreach (string path in valuePaths)
            {
                var (subKey, name) = Split(path);
                using var key = Registry.CurrentUser.OpenSubKey(subKey);
                if (key == null) { result[path] = null; continue; }
                if (name == "*")
                {
                    var values = new Dictionary<string, string>();
                    foreach (string valueName in key.GetValueNames())
                    {
                        string? encoded = Encode(key, valueName);
                        if (encoded != null)
                            values[valueName] = encoded;
                    }
                    result[path] = values.Count == 0
                        ? null
                        : JsonSerializer.Serialize(values);
                }
                else
                {
                    result[path] = Encode(key, name);
                }
            }
            return result;
        }

        public void Write(string valuePath, string? value)
        {
            var (subKey, name) = Split(valuePath);
            using var key = Registry.CurrentUser.CreateSubKey(subKey);
            if (key == null) return;
            if (name == "*")
            {
                foreach (string existing in key.GetValueNames())
                    key.DeleteValue(existing, throwOnMissingValue: false);
                if (value != null)
                {
                    var values = JsonSerializer
                        .Deserialize<Dictionary<string, string>>(value)
                        ?? new Dictionary<string, string>();
                    foreach (var pair in values)
                        Decode(key, pair.Key, pair.Value);
                }
            }
            else if (value == null)
            {
                key.DeleteValue(name, throwOnMissingValue: false);
            }
            else
            {
                Decode(key, name, value);
            }
        }

        // Preserve the registry value kind on restore: plain strings
        // stay readable, other kinds carry a one-letter tag.
        private static string? Encode(RegistryKey key, string name)
        {
            object? raw = key.GetValue(name, null,
                RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw == null) return null;
            return EncodeValue(key.GetValueKind(name), raw);
        }

        internal static string EncodeValue(RegistryValueKind kind,
            object raw) => kind switch
        {
            RegistryValueKind.String => "S:" + raw,
            RegistryValueKind.ExpandString => "E:" + raw,
            RegistryValueKind.MultiString => "M:"
                + JsonSerializer.Serialize((string[])raw),
            // Registry DWord/QWord surface as signed int/long. The
            // snapshot encoding is culture-invariant; DWord is the
            // unsigned bit pattern so high-bit custom values do not
            // become negative or localized text that rollback cannot
            // parse.
            RegistryValueKind.DWord => "D:" + unchecked((uint)(int)raw)
                .ToString(CultureInfo.InvariantCulture),
            RegistryValueKind.QWord => "Q:" + ((long)raw)
                .ToString(CultureInfo.InvariantCulture),
            RegistryValueKind.Binary => "B:"
                + Convert.ToBase64String((byte[])raw),
            _ => "S:" + raw
        };

        private static void Decode(RegistryKey key, string name,
            string encoded)
        {
            var decoded = DecodeValue(encoded);
            key.SetValue(name, decoded.Value, decoded.Kind);
        }

        internal static (object Value, RegistryValueKind Kind)
            DecodeValue(string encoded)
        {
            if (encoded.Length < 2 || encoded[1] != ':')
                return (encoded, RegistryValueKind.String);
            string body = encoded.Substring(2);
            return encoded[0] switch
            {
                'E' => (body, RegistryValueKind.ExpandString),
                'M' => (JsonSerializer.Deserialize<string[]>(body)
                    ?? Array.Empty<string>(),
                    RegistryValueKind.MultiString),
                'D' => (DecodeDWord(body), RegistryValueKind.DWord),
                'Q' => (long.Parse(body, CultureInfo.InvariantCulture),
                    RegistryValueKind.QWord),
                'B' => (Convert.FromBase64String(body),
                    RegistryValueKind.Binary),
                _ => (body, RegistryValueKind.String)
            };
        }

        private static int DecodeDWord(string body)
            => uint.TryParse(body, NumberStyles.None,
                    CultureInfo.InvariantCulture, out uint value)
                ? unchecked((int)value)
                // Legacy snapshots encoded the signed int directly.
                : int.Parse(body, CultureInfo.InvariantCulture);

        private static (string SubKey, string Name) Split(string path)
        {
            int i = path.LastIndexOf('|');
            return (path.Substring(0, i), path.Substring(i + 1));
        }
    }

    /// <summary>
    /// Privacy registry traces (RunMRU, TypedPaths, RecentDocs,
    /// WordWheelQuery). The only reversible cleaner category:
    /// snapshot before (value kinds preserved), delete, rollback restores
    /// (Missing deletes again). Recent/Jump List files are deleted
    /// directly with no quarantine copy, per advisor direction.
    /// </summary>
    public sealed class PrivacyTraces
    {
        public const string ActionId = "clean.privacy-registry.clear";
        public const string TargetId = "privacy-registry-traces";

        public static readonly IReadOnlyList<string> ValuePaths = new[]
        {
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU|*",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths|*",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs|*",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\WordWheelQuery|*"
        };

        private readonly IPrivacyRegistryStore _store;

        public PrivacyTraces(IPrivacyRegistryStore? store = null)
            => _store = store ?? new WindowsPrivacyRegistryStore();

        public IReadOnlyDictionary<string, string?> Capture()
            => _store.ReadAll(ValuePaths);

        public static StateValue SnapshotToState(
            IReadOnlyDictionary<string, string?> snapshot)
        {
            if (snapshot.Values.All(v => v == null))
                return new StateValue.Missing();
            return new StateValue.Text(JsonSerializer.Serialize(snapshot));
        }

        public static IReadOnlyDictionary<string, string?> StateToSnapshot(
            StateValue state)
        {
            if (state is StateValue.Missing)
                return ValuePaths.ToDictionary(p => p, _ => (string?)null);
            if (state is StateValue.Text text)
            {
                return JsonSerializer
                    .Deserialize<Dictionary<string, string?>>(text.Value)
                    ?? ValuePaths.ToDictionary(p => p, _ => (string?)null);
            }
            throw new InvalidOperationException(
                "Privacy snapshot state has an unexpected shape.");
        }

        public void Clear()
        {
            foreach (string path in ValuePaths)
                _store.Write(path, null);
        }

        public void Restore(IReadOnlyDictionary<string, string?> snapshot)
        {
            foreach (string path in ValuePaths)
                _store.Write(path,
                    snapshot.TryGetValue(path, out var value) ? value : null);
        }

        public IStateRestorer CreateRestorer() => new Restorer(this);

        private sealed class Restorer : IStateRestorer
        {
            private readonly PrivacyTraces _privacy;
            internal Restorer(PrivacyTraces privacy) => _privacy = privacy;
            public string ActionId => PrivacyTraces.ActionId;

            public Task<RestoreEntryResult> RestoreAsync(
                StateChangeEntry entry, CancellationToken ct)
            {
                try
                {
                    _privacy.Restore(
                        StateToSnapshot(entry.BeforeState));
                    return Task.FromResult(new RestoreEntryResult(true));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return Task.FromResult(
                        new RestoreEntryResult(false, ex.Message));
                }
            }
        }
    }
}
