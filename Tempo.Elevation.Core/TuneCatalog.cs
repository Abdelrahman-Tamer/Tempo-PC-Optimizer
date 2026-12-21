using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Tempo.Services.Elevation
{
    public sealed record RegistryDwordTarget(
        string SubKey,
        string ValueName,
        uint TargetValue);

    public sealed record SystemPrivacyTweakDefinition(
        string TweakId,
        IReadOnlyList<RegistryDwordTarget> Targets);

    public sealed record SafeServiceCatalogItem(
        string ServiceName,
        string DisplayNameEn,
        string DisplayNameAr,
        string ImpactEn,
        string ImpactAr);

    /// <summary>
    /// Closed authoritative definitions for elevated system-scope privacy tweaks
    /// and the curated non-critical safe services list shared between the UI and
    /// Tempo.ElevatedHelper. Zero overlap with HardcodedRedList.
    /// </summary>
    public static class TuneCatalog
    {
        public const string MissingStateToken = "__missing__";

        private static readonly IReadOnlyDictionary<string, SystemPrivacyTweakDefinition> SystemTweaksMap =
            new Dictionary<string, SystemPrivacyTweakDefinition>(StringComparer.Ordinal)
            {
                ["telemetry-required-only"] = new(
                    "telemetry-required-only",
                    new[]
                    {
                        new RegistryDwordTarget(
                            @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",
                            "AllowTelemetry",
                            1u)
                    }),
                ["delivery-optimization-no-peering"] = new(
                    "delivery-optimization-no-peering",
                    new[]
                    {
                        new RegistryDwordTarget(
                            @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization",
                            "DODownloadMode",
                            0u)
                    }),
                ["activity-history-off"] = new(
                    "activity-history-off",
                    new[]
                    {
                        new RegistryDwordTarget(
                            @"SOFTWARE\Policies\Microsoft\Windows\System",
                            "EnableActivityFeed",
                            0u),
                        new RegistryDwordTarget(
                            @"SOFTWARE\Policies\Microsoft\Windows\System",
                            "PublishUserActivities",
                            0u),
                        new RegistryDwordTarget(
                            @"SOFTWARE\Policies\Microsoft\Windows\System",
                            "UploadUserActivities",
                            0u)
                    })
            };

        private static readonly SafeServiceCatalogItem[] SafeServicesList =
        {
            new("Spooler", "Print Spooler", "مخزن الطباعة (Spooler)",
                "Printing pauses until the Print Spooler starts on demand.",
                "تتوقف الطباعة مؤقتًا حتى تبدأ الخدمة عند الطلب."),
            new("Fax", "Fax Service", "خدمة الفاكس (Fax)",
                "Legacy fax sending and receiving starts only when requested.",
                "تعمل خدمة إرسال واستقبال الفاكس عند الحاجة فقط."),
            new("MapsBroker", "Downloaded Maps Manager", "مدير الخرائط المحمّلة",
                "Offline Windows Maps updates wait until the Maps app opens.",
                "تنتظر تحديثات الخرائط دون اتصال حتى فتح تطبيق الخرائط."),
            new("XblAuthManager", "Xbox Live Auth Manager", "مدير مصادقة Xbox Live",
                "Xbox Live sign-in starts on demand when launching Xbox titles.",
                "يبدأ تسجيل دخول Xbox Live عند تشغيل ألعاب Xbox فقط."),
            new("XblGameSave", "Xbox Live Game Save", "حفظ ألعاب Xbox Live",
                "Xbox cloud save sync starts on demand when an Xbox game launches.",
                "تعمل مزامنة حفظ الألعاب السحابية عند تشغيل ألعاب Xbox فقط."),
            new("XboxNetApiSvc", "Xbox Live Networking", "شبكة Xbox Live",
                "Xbox multiplayer networking starts on demand when needed.",
                "تبدأ خدمات شبكة Xbox عند الحاجة إليها فقط."),
            new("SysMain", "SysMain (Superfetch)", "خدمة SysMain (التحميل المسبق)",
                "Stops background app preloading into RAM; apps launch slightly slower on HDDs.",
                "يوقف التحميل المسبق للتطبيقات في الذاكرة؛ قد يبطئ التشغيل قليلاً على الأقراص الميكانيكية."),
            new("DiagTrack", "Connected User Experiences & Telemetry", "تجارب المستخدم والتشخيص",
                "Reduces background Windows diagnostic telemetry collection.",
                "يقلل جمع بيانات التشخيص في الخلفية لنظام ويندوز."),
            new("WSearch", "Windows Search Indexer", "فهرسة بحث ويندوز",
                "Background file indexing pauses until requested; searches may take longer.",
                "يتوقف فهرس الملفات في الخلفية حتى الطلب؛ قد يستغرق البحث وقتًا أطول."),
            new("RemoteRegistry", "Remote Registry", "السجل البعيد (Remote Registry)",
                "Prevents remote registry access unless explicitly started on demand.",
                "يمنع الوصول البعيد للسجل إلا عند تشغيل الخدمة يدويًا.")
        };

        private static readonly IReadOnlyDictionary<string, SafeServiceCatalogItem> SafeServicesMap =
            SafeServicesList.ToDictionary(s => s.ServiceName, StringComparer.OrdinalIgnoreCase);

        public static IReadOnlyDictionary<string, SystemPrivacyTweakDefinition> SystemPrivacyTweaks => SystemTweaksMap;

        public static IReadOnlyList<SafeServiceCatalogItem> SafeServices => SafeServicesList;

        public static bool IsCuratedSafeService(string? serviceName)
        {
            if (string.IsNullOrWhiteSpace(serviceName))
                return false;

            string trimmed = serviceName.Trim();
            if (HardcodedRedList.IsCriticalService(trimmed)
                || !HardcodedRedList.ValidateTarget(RedListTargetKind.Service, trimmed).IsAllowed)
            {
                return false;
            }

            return SafeServicesMap.ContainsKey(trimmed);
        }

        public static bool TryGetSafeService(string? serviceName, out SafeServiceCatalogItem? item)
        {
            item = null;
            if (!IsCuratedSafeService(serviceName))
                return false;
            return SafeServicesMap.TryGetValue(serviceName!.Trim(), out item);
        }

        public static string BuildApplyStateJson(SystemPrivacyTweakDefinition def)
            => SerializeDwordSnapshot(def.Targets.Select(t => (t.ValueName, (uint?)t.TargetValue)));

        public static string SerializeDwordSnapshot(IEnumerable<(string ValueName, uint? Value)> entries)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var (name, val) in entries)
                    writer.WriteString(name, val.HasValue ? $"D:{val.Value.ToString(CultureInfo.InvariantCulture)}" : "M");
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        public static bool TryParseRestoreState(
            SystemPrivacyTweakDefinition def,
            string desiredState,
            out Dictionary<string, uint?> parsedValues,
            out string error)
        {
            parsedValues = new Dictionary<string, uint?>(StringComparer.Ordinal);
            error = string.Empty;

            if (string.Equals(desiredState, MissingStateToken, StringComparison.Ordinal))
            {
                foreach (var target in def.Targets)
                    parsedValues[target.ValueName] = null;
                return true;
            }

            var allowedNames = def.Targets.Select(t => t.ValueName).ToHashSet(StringComparer.Ordinal);
            try
            {
                using var doc = JsonDocument.Parse(desiredState, new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 4
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "desiredState must be a JSON object.";
                    return false;
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!allowedNames.Contains(prop.Name) || prop.Value.ValueKind != JsonValueKind.String)
                    {
                        error = $"Disallowed or invalid value entry '{prop.Name}'.";
                        return false;
                    }

                    string raw = prop.Value.GetString() ?? string.Empty;
                    if (string.Equals(raw, "M", StringComparison.Ordinal))
                    {
                        parsedValues[prop.Name] = null;
                    }
                    else if (raw.StartsWith("D:", StringComparison.Ordinal)
                             && uint.TryParse(raw.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out uint dwordVal))
                    {
                        parsedValues[prop.Name] = dwordVal;
                    }
                    else
                    {
                        error = $"Invalid encoded registry state '{raw}' for '{prop.Name}'.";
                        return false;
                    }
                }

                if (parsedValues.Count != allowedNames.Count)
                {
                    error = "desiredState must include every allowlisted value for the tweak.";
                    return false;
                }

                return true;
            }
            catch (JsonException ex)
            {
                error = "Invalid desiredState JSON: " + ex.Message;
                return false;
            }
        }
    }
}
