using System.Reflection;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

#if STEAM_ONLY
const string AppName = "The Bazaar Russian Steam Patcher";
const string PatchResourceName = "Patch/steam-translation-patch.json";
const string OverridePatchResourceName = "Patch/steam-quality-overrides.json";
const string GlossaryResourceName = "Patch/steam-glossary.json";
#else
const string AppName = "The Bazaar Russian Patcher";
const string PatchResourceName = "Patch/translation-patch.json";
#endif
const string BackupDirName = ".rus_patch_backups";
string[] dataJsonFileNames =
[
    "cards.json",
    "tooltips.json",
    "challenges.json",
    "gamemodes.json",
    "levelups.json",
    "seasons.json",
    "monsters.json",
    "maintenance.json"
];

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (OperatingSystem.IsWindows()) Console.Title = AppName;

var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
var localLow = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    "AppData",
    "LocalLow");

var cacheRoot = Path.Combine(localLow, "Tempo Storm", "The Bazaar", "prod", "cache");
var macCacheRoots = new[]
{
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Tempo Storm", "The Bazaar"),
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "unity.Tempo Storm.The Bazaar"),
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "com.TempoStorm.TheBazaar"),
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "unity.Tempo Storm.The Bazaar")
};
var launcherStreamingAssets = Path.Combine(
    appData,
    "Tempo Launcher - Beta",
    "game",
    "buildx64",
    "TheBazaar_Data",
    "StreamingAssets");

var patch = LoadPatch();
#if STEAM_ONLY
var glossary = LoadGlossary();
patch = LoadPatch(OverridePatchResourceName, patch);
patch = PatchCatalog.Normalize(patch, glossary.Normalize);
#endif
// macOS beta touches user caches only; signed .app bundles remain untouched.
var steamStreamingAssets = OperatingSystem.IsMacOS() ? new List<string>() : FindSteamStreamingAssets().ToList();
#if STEAM_ONLY
var steamOnly = true;
var tempoOnly = false;
#else
var steamOnly = args.Any(a => a.Equals("--steam-only", StringComparison.OrdinalIgnoreCase));
var tempoOnly = args.Any(a => a.Equals("--tempo-only", StringComparison.OrdinalIgnoreCase));
// Default-from-binary-name: shipping two copies of the binary —
// "TheBazaarRusPatcher-Steam.exe" / "TheBazaarRusPatcher-Tempo.exe" —
// lets each one auto-target the correct launcher without the user
// having to pass a flag. The flag still wins if explicitly given.
if (!steamOnly && !tempoOnly)
{
    var procPath = Environment.ProcessPath ?? "";
    var exeName = Path.GetFileNameWithoutExtension(procPath);
    if (exeName.EndsWith("-Steam", StringComparison.OrdinalIgnoreCase)) steamOnly = true;
    else if (exeName.EndsWith("-Tempo", StringComparison.OrdinalIgnoreCase)) tempoOnly = true;
}
if (steamOnly && tempoOnly)
{
    Console.WriteLine("Cannot combine --steam-only and --tempo-only. Pick one or neither.");
    return;
}
#endif
var assumeYes = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
#if STEAM_ONLY
var strictExact = args.Any(a =>
    a.Equals("--strict-exact", StringComparison.OrdinalIgnoreCase)
    || a.Equals("--exact-only", StringComparison.OrdinalIgnoreCase));
#else
var strictExact = false;
#endif
var updateManifests = args.Any(a => a.Equals("--update-manifest", StringComparison.OrdinalIgnoreCase));

// Explicit game StreamingAssets path passed by the installer (or user). When
// supplied, this overrides Steam auto-discovery so users with games in
// non-default libraries can still patch. Accepts:
//   --game-path "<path>"   or   --game-path=<path>
//   --steam-path "<path>"  or   --steam-path=<path>   (alias)
string? explicitGamePath = ExtractValueArg(args, new[] { "--game-path", "--steam-path" });
string? explicitCachePath = ExtractValueArg(args, new[] { "--cache-path" });
if (!string.IsNullOrWhiteSpace(explicitCachePath))
{
    explicitCachePath = Path.GetFullPath(explicitCachePath.Trim().Trim('"'));
    if (!LooksLikeGameCache(explicitCachePath))
    {
        Console.WriteLine("--cache-path: папка не похожа на кэш The Bazaar (не найдены игровые данные).");
        return;
    }
    if (OperatingSystem.IsMacOS() && explicitCachePath.Split(Path.DirectorySeparatorChar).Any(part => part.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
    {
        Console.WriteLine("--cache-path: папка внутри .app не поддерживается; выберите пользовательский кэш.");
        return;
    }
}
if (!string.IsNullOrWhiteSpace(explicitGamePath))
{
    if (OperatingSystem.IsMacOS())
    {
        Console.WriteLine("На macOS предварительная версия работает только с пользовательским кэшем; используйте --cache-path.");
        return;
    }
    explicitGamePath = explicitGamePath.Trim().Trim('"');
    if (!Directory.Exists(explicitGamePath))
    {
        Console.WriteLine($"--game-path: каталог не найден: {explicitGamePath}");
        return;
    }
    if (!File.Exists(Path.Combine(explicitGamePath, "cards.json")))
    {
        Console.WriteLine($"--game-path: в каталоге нет cards.json (ожидалась папка StreamingAssets): {explicitGamePath}");
        return;
    }
    var full = Path.GetFullPath(explicitGamePath);
    // Prepend so the user-supplied path is patched first; do not duplicate.
    steamStreamingAssets.RemoveAll(p => string.Equals(Path.GetFullPath(p), full, StringComparison.OrdinalIgnoreCase));
    steamStreamingAssets.Insert(0, full);
}

static string? ExtractValueArg(string[] argv, string[] names)
{
    for (int i = 0; i < argv.Length; i++)
    {
        var a = argv[i];
        foreach (var n in names)
        {
            if (a.Equals(n, StringComparison.OrdinalIgnoreCase) && i + 1 < argv.Length)
                return argv[i + 1];
            if (a.StartsWith(n + "=", StringComparison.OrdinalIgnoreCase))
                return a.Substring(n.Length + 1);
        }
    }
    return null;
}

if (args.Any(a => a.Equals("--restore", StringComparison.OrdinalIgnoreCase)))
{
    RestoreAll();
    return;
}

if (args.Any(a => a.Equals("--paths", StringComparison.OrdinalIgnoreCase)))
{
    PrintTargets();
    return;
}

if (args.Any(a => a.Equals("--verify-patch", StringComparison.OrdinalIgnoreCase)))
{
    VerifyPatch();
    return;
}

if (args.Any(a => a.Equals("--check", StringComparison.OrdinalIgnoreCase)))
{
    CheckAll();
    return;
}

if (args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)))
{
    InstallAll();
    return;
}

while (true)
{
    Console.Clear();
    Console.WriteLine(AppName);
    Console.WriteLine();
    Console.WriteLine("1. Установить русификатор");
    Console.WriteLine("2. Восстановить последний бэкап");
    Console.WriteLine("3. Показать найденные пути");
    Console.WriteLine("4. Проверить встроенный патч");
    Console.WriteLine("5. Проверить изменения без установки");
    if (OperatingSystem.IsMacOS()) Console.WriteLine("6. Указать папку кэша вручную");
    Console.WriteLine("0. Выход");
    Console.WriteLine();
    Console.Write("Выбор: ");

    var menuInput = Console.ReadLine();
    if (menuInput is null) return;
    switch (menuInput.Trim())
    {
        case "1":
            InstallAll();
            Pause();
            break;
        case "2":
            RestoreAll();
            Pause();
            break;
        case "3":
            PrintTargets();
            Pause();
            break;
        case "4":
            VerifyPatch();
            Pause();
            break;
        case "5":
            CheckAll();
            Pause();
            break;
        case "6" when OperatingSystem.IsMacOS():
            Console.Write("Перетащите папку кэша в окно или вставьте путь: ");
            var selected = Console.ReadLine()?.Trim().Trim('"', '\'');
            try
            {
                // Terminal drag-and-drop may escape spaces with a backslash.
                if (selected is not null) selected = selected.Replace("\\ ", " ");
                var full = string.IsNullOrWhiteSpace(selected) ? "" : Path.GetFullPath(selected);
                if (!LooksLikeGameCache(full) || full.Split(Path.DirectorySeparatorChar).Any(part => part.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
                    Console.WriteLine("Папка не похожа на пользовательский кэш The Bazaar.");
                else
                {
                    explicitCachePath = full;
                    Console.WriteLine($"Выбран кэш: {full}");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                Console.WriteLine("Не удалось прочитать путь к кэшу.");
            }
            Pause();
            break;
        case "0":
            return;
    }
}

void CheckAll()
{
    InstallOrCheck(dryRun: true);
}

void InstallAll()
{
    if (!ConfirmDisclaimer())
    {
        Console.WriteLine("Установка отменена.");
        return;
    }

    InstallOrCheck(dryRun: false);
}

void InstallOrCheck(bool dryRun)
{
    if (!dryRun && !EnsureGameClosed())
    {
        return;
    }

    var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
    var targets = GetInstallTargets().Where(t => Directory.Exists(t.Root)).ToList();

    if (!dryRun && OperatingSystem.IsMacOS() && explicitCachePath is null && targets.Count > 1)
    {
        Console.WriteLine("Найдено несколько игровых кэшей. Сначала проверьте пути и выберите нужный через пункт 6 или --cache-path.");
        foreach (var target in targets) Console.WriteLine($"  {target.Root}");
        return;
    }

    if (targets.Count == 0)
    {
        Console.WriteLine("Не найдено ни одного пути для установки.");
        return;
    }

    Console.WriteLine();
    Console.WriteLine(dryRun ? "Проверка без установки..." : "Установка русификатора...");
    Console.WriteLine($"Строк перевода в патче: {patch.TranslationCount:N0}");

    var failed = 0;
    foreach (var target in targets)
    {
        Console.WriteLine();
        Console.WriteLine($"[{target.Name}] {target.Root}");

        try
        {
            if (target.Kind == TargetKind.Cache)
            {
                PatchCache(target.Root, stamp, dryRun);
            }
            else
            {
                PatchStreamingAssets(target.Root, stamp, dryRun);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            // The most common cause is a file held by the running game / launcher.
            // Don't abort the whole install — log this target and try the next.
            failed++;
            Console.WriteLine($"  ОШИБКА: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"  Этот путь не пропатчен. Полностью закройте игру и лаунчер и запустите снова.");
        }
    }

    Console.WriteLine();
    if (failed > 0)
    {
        Console.WriteLine($"Завершено с ошибками ({failed}). Запустите снова после закрытия игры.");
    }
    else
    {
        Console.WriteLine(dryRun
            ? "Проверка завершена. Файлы не изменялись."
            : "Готово. Полностью закройте игру и лаунчер, затем запустите заново.");
    }
}

// Pre-flight: the patcher opens GameData.db ReadWrite and copies several JSON
// files; if the game or launcher still holds them, File.Copy / Sqlite throws
// IOException and the install only partially completes. Warn the user first.
bool EnsureGameClosed()
{
    var running = System.Diagnostics.Process
        .GetProcesses()
        .Where(p =>
        {
            try
            {
                return p.ProcessName.Equals("TheBazaar", StringComparison.OrdinalIgnoreCase)
                    || p.ProcessName.Equals("The Bazaar", StringComparison.OrdinalIgnoreCase)
                    || p.ProcessName.StartsWith("Tempo Launcher", StringComparison.OrdinalIgnoreCase)
                    || p.ProcessName.Equals("tempo-launcher-beta", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        })
        .Select(p => $"{p.ProcessName} (PID {p.Id})")
        .ToList();

    if (running.Count == 0) return true;

    Console.WriteLine();
    Console.WriteLine("⚠ Запущен(ы) процесс(ы): " + string.Join(", ", running));
    Console.WriteLine("Полностью закройте игру и лаунчер перед установкой — иначе файлы будут заблокированы.");
    if (assumeYes)
    {
        Console.WriteLine("--yes указан: продолжаем (на свой риск).");
        return true;
    }
    Console.Write("Продолжить всё равно? Введите YES чтобы продолжить, иначе любую другую строку для отмены: ");
    return string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal);
}

bool ConfirmDisclaimer()
{
    if (assumeYes)
    {
        return true;
    }

    Console.WriteLine();
    Console.WriteLine("ВНИМАНИЕ");
    Console.WriteLine("Это неофициальный фанатский перевод.");
    Console.WriteLine("Проект не связан с разработчиками The Bazaar.");
    Console.WriteLine("Патчер изменяет локальные файлы игры на вашем компьютере.");
    Console.WriteLine("Используйте на свой риск. Перед изменениями будет создан бэкап.");
    Console.WriteLine();
    Console.Write("Продолжить установку? Введите YES: ");

    return string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal);
}

void PatchCache(string root, string stamp, bool dryRun)
{
    if (OperatingSystem.IsMacOS() && !dryRun)
    {
        // Verify both databases before changing any user files; a bad ZIP must
        // not leave the cache half-installed.
        PatchGameDataDatabaseIfPresent(root, stamp, dryRun: true);
        PatchCachedGameDataArchiveIfPresent(root, stamp, dryRun: true);
    }
    PatchTranslationDatabases(root, stamp, dryRun);
    PatchDataJsonFiles(root, stamp, dryRun);
    PatchGameDataDatabaseIfPresent(root, stamp, dryRun);
    PatchCachedGameDataArchiveIfPresent(root, stamp, dryRun);
    EnsureRussianLocaleInMaintenance(root, stamp, dryRun);

    // manifest.json's ETags are sent by the game in If-None-Match to the
    // Tempo Storm CDN on every launch. As long as those ETags match what
    // the CDN currently has, the server returns 304 and the game keeps the
    // cached archive even if its MD5 no longer matches the ETag. The client
    // still extracts that archive on each launch, so we MUST leave the CDN
    // ETags in manifest.json alone; rewriting them to our patched-file
    // MD5s makes the conditional GET miss and the CDN sends a fresh
    // English copy with 200, wiping the patch. Only update on explicit
    // --update-manifest opt-in, kept around for diagnostics.
    if (updateManifests)
    {
        UpdateManifestIfExists(Path.Combine(root, "manifest.json"), root, dryRun);
        UpdateManifestIfExists(Path.Combine(root, "translations", "manifest.json"), Path.Combine(root, "translations"), dryRun);
    }
}

// maintenance.json has a "status.locales" array of {id, displayName} entries.
// The in-game Settings → Language picker is populated from this list. Without
// ru-RU here the user can't select Russian, so we inject it. The game's CDN
// ETag is preserved, but a fresh server response replaces this file. This is
// a cache-only change, NOT a persistent registration in the runtime picker.
void EnsureRussianLocaleInMaintenance(string root, string stamp, bool dryRun)
{
    var path = Path.Combine(root, "maintenance.json");
    if (!File.Exists(path)) return;

    JsonNode? document;
    try
    {
        document = JsonNode.Parse(File.ReadAllText(path));
    }
    catch
    {
        Console.WriteLine("  maintenance.json: не удалось прочитать (пропущено).");
        return;
    }
    if (document is not JsonObject root_obj) return;

    if (root_obj["status"] is not JsonObject status) return;
    if (status["locales"] is not JsonArray locales) return;

    // Already present?
    foreach (var node in locales)
    {
        if (node is JsonObject entry
            && entry["id"]?.GetValueKind() == JsonValueKind.String
            && entry["id"]!.GetValue<string>().Equals("ru-RU", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("  maintenance.json: ru-RU есть в локальном кэше; сервер может заменить список при запуске.");
            return;
        }
    }

    if (dryRun)
    {
        Console.WriteLine("  maintenance.json: будет добавлена локаль ru-RU (\"Русский\")");
        return;
    }

    BackupExistingFile(root, path, stamp);
    locales.Add(new JsonObject { ["id"] = "ru-RU", ["displayName"] = "Русский" });
    File.WriteAllText(path, document.ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));
    Console.WriteLine("  maintenance.json: ru-RU добавлена только в кэш; появление в меню после загрузки с сервера не гарантировано.");
}

void PatchStreamingAssets(string root, string stamp, bool dryRun)
{
    PatchDataJsonFiles(root, stamp, dryRun);
    PatchGameDataDatabaseIfPresent(root, stamp, dryRun);
    UpdateManifestIfExists(Path.Combine(root, "manifest.json"), root, dryRun);
}

void PatchGameDataDatabaseIfPresent(string root, string stamp, bool dryRun)
{
    var dbPath = Path.Combine(root, "GameData.db");
    if (!File.Exists(dbPath))
    {
        return;
    }

    if (!dryRun)
    {
        BackupExistingFile(root, dbPath, stamp);
    }

    var (totalChanged, perTable, skippedAmbiguous) = PatchGameDataDatabase(dbPath, dryRun);
    foreach (var (table, n) in perTable)
    {
        Console.WriteLine(dryRun
            ? $"  GameData.db/{table}: будет обновлено текстов {n:N0}"
            : $"  GameData.db/{table}: обновлено текстов {n:N0}");
    }
    if (skippedAmbiguous > 0)
    {
        Console.WriteLine($"  GameData.db: пропущено неоднозначных текстов {skippedAmbiguous:N0}");
    }
    if (perTable.Count == 0)
    {
        Console.WriteLine($"  GameData.db: переводимых строк не найдено");
    }
}

// The current client unpacks this cached archive on every startup, even when
// the server responds 304. Patch a staged copy so the next extraction retains
// the translations; keep the server's manifest ETag unchanged.
void PatchCachedGameDataArchiveIfPresent(string root, string stamp, bool dryRun)
{
    var archivePath = Path.Combine(root, "GameData.db.zip");
    if (!File.Exists(archivePath)) return;

    var workDb = Path.Combine(Path.GetTempPath(), $"bazaar-rus-{Guid.NewGuid():N}.db");
    var stagedArchive = Path.Combine(root, $".gamedata-{Guid.NewGuid():N}.tmp");
    try
    {
        using (var zip = ZipFile.OpenRead(archivePath))
        {
            var entries = zip.Entries.Where(e => e.FullName == "GameData.db").ToList();
            if (entries.Count != 1)
                throw new InvalidDataException("GameData.db.zip должен содержать ровно один GameData.db");
            using var source = entries[0].Open();
            using var destination = new FileStream(workDb, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(destination);
        }

        var (changed, _, skipped) = PatchGameDataDatabase(workDb, dryRun);
        if (skipped > 0)
            Console.WriteLine($"  GameData.db.zip: пропущено неоднозначных текстов {skipped:N0}");
        if (changed == 0)
        {
            Console.WriteLine("  GameData.db.zip: переводимых строк не найдено");
            return;
        }

        if (dryRun)
        {
            Console.WriteLine($"  GameData.db.zip: будет обновлено текстов {changed:N0}");
            return;
        }

        File.Copy(archivePath, stagedArchive, overwrite: false);
        using (var zip = ZipFile.Open(stagedArchive, ZipArchiveMode.Update))
        {
            var oldEntry = zip.GetEntry("GameData.db")
                ?? throw new InvalidDataException("GameData.db отсутствует в архиве");
            var modified = oldEntry.LastWriteTime;
            var attributes = oldEntry.ExternalAttributes;
            oldEntry.Delete();
            var newEntry = zip.CreateEntry("GameData.db", CompressionLevel.Optimal);
            newEntry.LastWriteTime = modified;
            newEntry.ExternalAttributes = attributes;
            using var source = File.OpenRead(workDb);
            using var destination = newEntry.Open();
            source.CopyTo(destination);
        }

        BackupExistingFile(root, archivePath, stamp);
        File.Replace(stagedArchive, archivePath, destinationBackupFileName: null);
        Console.WriteLine($"  GameData.db.zip: обновлено текстов {changed:N0}");
    }
    finally
    {
        if (File.Exists(workDb)) File.Delete(workDb);
        if (File.Exists(stagedArchive)) File.Delete(stagedArchive);
    }
}

// Glossary of {tooltip-Id -> {Tag, Keyword}} Russian translations used to
// rewrite the `tooltips` table BLOB inside GameData.db. The table is a single
// row whose Data is a JSON object keyed by the tooltip's textual Id (e.g.
// "Burn", "Charge", "When Sold:"); each value has Tag and Keyword which the
// game surfaces verbatim on every card.
Dictionary<string, (string Tag, string Keyword)> GameDataTooltips()
{
    var result = new Dictionary<string, (string Tag, string Keyword)>(StringComparer.Ordinal);
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Patch/gamedata-tooltips.json");
    if (stream is null) return result;
    using var doc = JsonDocument.Parse(stream);
    foreach (var prop in doc.RootElement.EnumerateObject())
    {
        var tag = prop.Value.TryGetProperty("Tag", out var t) ? (t.GetString() ?? "") : "";
        var kw = prop.Value.TryGetProperty("Keyword", out var k) ? (k.GetString() ?? "") : "";
        result[prop.Name] = (tag, kw);
    }
    return result;
}

(int total, List<(string table, int n)> perTable, int skippedAmbiguous) PatchGameDataDatabase(string dbPath, bool dryRun)
{
    // Tables in GameData.db whose Data BLOB is a JSON document containing
    // the same {Key, Text} translatable nodes as the loose *.json files.
    // Schema: (Id [TEXT|INT] PRIMARY KEY, Data BLOB) STRICT, WITHOUT ROWID
    string[] blobTables = { "cards", "challenges", "collectibles", "game_modes", "level_ups", "monsters", "seasons" };

    var perTable = new List<(string, int)>();
    var totalChanged = 0;
    var totalSkipped = 0;

    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = dbPath,
        Mode = dryRun ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
        // The game may replace this file while the patcher menu stays open.
        Pooling = false
    }.ToString();

    using var connection = new SqliteConnection(connectionString);
    connection.Open();

    using var transaction = dryRun ? null : connection.BeginTransaction();

    foreach (var table in blobTables)
    {
        // Skip tables that don't exist (older or newer GameData.db schemas)
        using (var existsCmd = connection.CreateCommand())
        {
            existsCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$t";
            existsCmd.Parameters.AddWithValue("$t", table);
            if (existsCmd.ExecuteScalar() is null) continue;
        }

        var rows = new List<(object id, byte[] data)>();
        using (var sel = connection.CreateCommand())
        {
            sel.CommandText = $"SELECT Id, Data FROM {table}";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetValue(0);
                var blob = (byte[])r["Data"];
                rows.Add((id, blob));
            }
        }

        var skipAmbig = steamOnly && patch.HasExactTranslations;
        var tableChanged = 0;
        foreach (var (id, data) in rows)
        {
            JsonNode? node;
            try
            {
                var json = Encoding.UTF8.GetString(data);
                node = JsonNode.Parse(json);
            }
            catch
            {
                // Some tables (e.g. seasons / level_ups in older schemas) may
                // ship non-JSON blobs. Skip silently rather than abort the
                // whole transaction.
                continue;
            }
            if (node is null) continue;

            var ambiguousKeys = skipAmbig
                ? FindAmbiguousPatchKeys(node)
                : new HashSet<string>();
            int changed = 0, skipped = 0;
            PatchNode(node, ambiguousKeys, ref changed, ref skipped);
            totalSkipped += skipped;
            if (changed == 0) continue;
            tableChanged += changed;

            if (!dryRun)
            {
                var updatedJson = node.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = false,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                var updatedBytes = Encoding.UTF8.GetBytes(updatedJson);

                using var upd = connection.CreateCommand();
                upd.Transaction = transaction;
                upd.CommandText = $"UPDATE {table} SET Data = $d WHERE Id = $i";
                upd.Parameters.AddWithValue("$d", updatedBytes);
                upd.Parameters.AddWithValue("$i", id);
                upd.ExecuteNonQuery();
            }
        }

        if (tableChanged > 0)
        {
            perTable.Add((table, tableChanged));
            totalChanged += tableChanged;
        }
    }

    // The `tooltips` table is a single row whose Data is a dict of
    // {tooltip-Id -> {Tag, Keyword, ...}}. PatchNode's IsTooltipTextNode only
    // matches via patch.TryTranslate(id, current), and our format=1 patch is
    // keyed by 32-char hashes — not human strings like "Burn" — so PatchNode
    // never resolves a translation here. Instead we overlay an explicit
    // {Id -> {Tag, Keyword}} map shipped as gamedata-tooltips.json.
    var tooltipTranslations = GameDataTooltips();
    const string oldRageEnglish = "Reach 100 Rage to become Enraged, removing Slow and Freeze from your items. When Enraged, your item cooldowns are reduced by 10%";
    const string newRageEnglish = "Reach 100 Rage to become Enraged, removing Slow and Freeze from your items";
    const string oldRageRussian = "Достигнув 100 ярости, вы впадаете в ярость: с ваших предметов снимаются замедление и заморозка. Пока вы в ярости, время восстановления предметов сокращено на 10%";
    bool? hasNewRageData = null;
    bool HasNewRageData()
    {
        if (hasNewRageData.HasValue) return hasNewRageData.Value;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='cards'";
        if (cmd.ExecuteScalar() is null)
        {
            hasNewRageData = false;
            return false;
        }
        // This Integrated HUD key was introduced alongside the Rage change.
        // It remains in the JSON even when a previous patcher translated Text.
        cmd.CommandText = "SELECT 1 FROM cards WHERE instr(CAST(Data AS TEXT), $key) > 0 LIMIT 1";
        cmd.Parameters.AddWithValue("$key", "a8166ff410a2ea23fc4638faffbb7a4c");
        hasNewRageData = cmd.ExecuteScalar() is not null;
        return hasNewRageData.Value;
    }
    if (tooltipTranslations.Count > 0)
    {
        using (var existsCmd = connection.CreateCommand())
        {
            existsCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='tooltips'";
            if (existsCmd.ExecuteScalar() is not null)
            {
                var tooltipRows = new List<(object id, byte[] data)>();
                using (var sel = connection.CreateCommand())
                {
                    sel.CommandText = "SELECT Id, Data FROM tooltips";
                    using var r = sel.ExecuteReader();
                    while (r.Read())
                    {
                        tooltipRows.Add((r.GetValue(0), (byte[])r["Data"]));
                    }
                }

                var tooltipsChanged = 0;
                foreach (var (id, data) in tooltipRows)
                {
                    JsonObject? node;
                    try
                    {
                        var json = Encoding.UTF8.GetString(data);
                        node = JsonNode.Parse(json) as JsonObject;
                    }
                    catch
                    {
                        continue;
                    }
                    if (node is null) continue;

                    var rowChanged = 0;
                    foreach (var prop in node.ToList())
                    {
                        if (prop.Value is not JsonObject entry) continue;
                        if (!tooltipTranslations.TryGetValue(prop.Key, out var ru)) continue;

                        if (entry.TryGetPropertyValue("Tag", out var tagNode)
                            && tagNode is not null
                            && tagNode.GetValueKind() == JsonValueKind.String
                            && ru.Tag.Length > 0
                            && tagNode.GetValue<string>() != ru.Tag)
                        {
                            entry["Tag"] = ru.Tag;
                            rowChanged++;
                        }

                        if (entry.TryGetPropertyValue("Keyword", out var kwNode)
                            && kwNode is not null
                            && kwNode.GetValueKind() == JsonValueKind.String
                            && ru.Keyword.Length > 0)
                        {
                            var current = kwNode.GetValue<string>();
                            var translated = ru.Keyword;
                            if (prop.Key == "Rage")
                            {
                                // The base effect changed in 20.3. Avoid applying
                                // the newer wording to a still-cached older database.
                                if (current == oldRageEnglish)
                                    translated = oldRageRussian;
                                else if (current == oldRageRussian)
                                    translated = HasNewRageData() ? ru.Keyword : oldRageRussian;
                                else if (current != newRageEnglish && current != ru.Keyword)
                                    continue; // Unknown future wording: do not overwrite it.
                            }
                            if (current != translated)
                            {
                                entry["Keyword"] = translated;
                                rowChanged++;
                            }
                        }
                    }

                    if (rowChanged == 0) continue;
                    tooltipsChanged += rowChanged;

                    if (!dryRun)
                    {
                        var updatedJson = node.ToJsonString(new JsonSerializerOptions
                        {
                            WriteIndented = false,
                            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                        });
                        var updatedBytes = Encoding.UTF8.GetBytes(updatedJson);

                        using var upd = connection.CreateCommand();
                        upd.Transaction = transaction;
                        upd.CommandText = "UPDATE tooltips SET Data = $d WHERE Id = $i";
                        upd.Parameters.AddWithValue("$d", updatedBytes);
                        upd.Parameters.AddWithValue("$i", id);
                        upd.ExecuteNonQuery();
                    }
                }

                if (tooltipsChanged > 0)
                {
                    perTable.Add(("tooltips", tooltipsChanged));
                    totalChanged += tooltipsChanged;
                }
            }
        }
    }

    if (!dryRun && transaction is not null)
    {
        transaction.Commit();
    }

    return (totalChanged, perTable, totalSkipped);
}

void PatchDataJsonFiles(string root, string stamp, bool dryRun)
{
    var paths = EnumerateDataJsonFiles(root).ToList();
    if (paths.Count == 0)
    {
        Console.WriteLine("  *.json: не найден.");
        return;
    }

    foreach (var path in paths)
    {
        PatchJsonFile(root, path, stamp, dryRun);
    }
}

IEnumerable<string> EnumerateDataJsonFiles(string root)
{
    if (!Directory.Exists(root))
    {
        yield break;
    }

    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var fileName in dataJsonFileNames)
    {
        var path = Path.Combine(root, fileName);
        if (File.Exists(path) && seen.Add(Path.GetFullPath(path)))
        {
            yield return path;
        }
    }

    foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly)
        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
    {
        if (string.Equals(Path.GetFileName(path), "manifest.json", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        if (seen.Add(Path.GetFullPath(path)))
        {
            yield return path;
        }
    }
}

void PatchTranslationDatabases(string root, string stamp, bool dryRun)
{
    var translationsDir = Path.Combine(root, "translations");
    if (!Directory.Exists(translationsDir))
    {
        if (dryRun)
        {
            Console.WriteLine("  translations: будет создана папка.");
            Console.WriteLine($"  ru-RU.bytes: будет создана база перевода ({patch.KeyTranslations.Count:N0} строк)");
            return;
        }

        Directory.CreateDirectory(translationsDir);
    }

#if STEAM_ONLY
    var ruDbPath = Path.Combine(translationsDir, "ru-RU.bytes");
    var willCreateRuDb = EnsureTranslationDatabase(root, ruDbPath, stamp, dryRun);
    var dbFiles = Directory.EnumerateFiles(translationsDir, "*.bytes", SearchOption.TopDirectoryOnly)
        .OrderBy(path => string.Equals(Path.GetFileName(path), "ru-RU.bytes", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
        .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
        .ToList();
#else
    // Only patch ru-RU.bytes — the other language databases (de-DE/es-ES/it-IT/
    // ko-KR/pt-BR/tr-TR/zh-CN) are the game's localization for OTHER languages
    // and must stay intact. Earlier versions iterated every *.bytes file in the
    // translations/ folder and wrote Russian rows into all of them, which
    // turned a player's German/Italian/etc. locale into Russian and counted
    // each as "updated strings 14 0xx" in the install report.
    //
    // The game's CDN serves no ru-RU locale (HTTP 404 — Russian is not an
    // official language), so ru-RU.bytes can never arrive on its own: create
    // it here and let the upsert in PatchTranslationDatabase fill every row.
    var ruDb = Path.Combine(translationsDir, "ru-RU.bytes");
    var willCreateRuDb = EnsureTranslationDatabase(root, ruDb, stamp, dryRun);
    var dbFiles = File.Exists(ruDb) ? new List<string> { ruDb } : new List<string>();
#endif

    if (dbFiles.Count == 0)
    {
        if (!willCreateRuDb)
        {
            Console.WriteLine("  translations/*.bytes not found.");
        }
        return;
    }

    foreach (var dbPath in dbFiles)
    {
        var fileName = Path.GetFileName(dbPath);
        if (!ValidateTranslationDatabase(dbPath, out var reason))
        {
            Console.WriteLine($"  {fileName}: skipped ({reason})");
            continue;
        }

        if (!dryRun && !(OperatingSystem.IsMacOS() && willCreateRuDb && string.Equals(fileName, "ru-RU.bytes", StringComparison.OrdinalIgnoreCase)))
        {
            BackupExistingFile(root, dbPath, stamp);
        }

        var changed = PatchTranslationDatabase(dbPath, dryRun);
        if (!dryRun && OperatingSystem.IsMacOS() && willCreateRuDb && string.Equals(fileName, "ru-RU.bytes", StringComparison.OrdinalIgnoreCase))
            RecordCreatedTranslation(root, dbPath, stamp);
        Console.WriteLine(dryRun
            ? $"  {fileName}: will update strings {changed:N0}"
            : $"  {fileName}: updated strings {changed:N0}");
    }
}

bool EnsureTranslationDatabase(string root, string ruDbPath, string stamp, bool dryRun)
{
    if (File.Exists(ruDbPath))
    {
        return false;
    }

    if (dryRun)
    {
        Console.WriteLine($"  ru-RU.bytes: будет создана база перевода ({patch.KeyTranslations.Count:N0} строк)");
        return true;
    }

    BackupExistingFile(root, ruDbPath, stamp);
    CreateTranslationDatabase(ruDbPath);
    if (OperatingSystem.IsMacOS()) RecordCreatedTranslation(root, ruDbPath, stamp);
    Console.WriteLine("  ru-RU.bytes: создана база перевода");
    return true;
}

void CreateTranslationDatabase(string dbPath)
{
    Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = dbPath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = false
    }.ToString();

    using var connection = new SqliteConnection(connectionString);
    connection.Open();

    using var command = connection.CreateCommand();
    command.CommandText = """
        CREATE TABLE translation
        (
            hash TEXT PRIMARY KEY,
            text TEXT NOT NULL
        ) WITHOUT ROWID
        """;
    command.ExecuteNonQuery();
}

void PatchJsonFile(string root, string path, string stamp, bool dryRun)
{
    var fileName = Path.GetFileName(path);
    if (!ValidatePatchableJson(path, out var reason))
    {
        Console.WriteLine($"  {fileName}: пропущено ({reason})");
        return;
    }

    if (!dryRun)
    {
        BackupExistingFile(root, path, stamp);
    }

    // Only skip ambiguous keys when we actually have exact (key, sourceText)
    // translations to fall back on. With a plain format=1 patch (one Russian
    // per Key) skipping leaves the Steam build mostly English — apply the
    // single available translation to every occurrence instead.
    var result = PatchJsonTextByKey(path, dryRun, skipAmbiguousKeys: steamOnly && patch.HasExactTranslations);
    Console.WriteLine(dryRun
        ? $"  {fileName}: будет обновлено текстов {result.Changed:N0}"
        : $"  {fileName}: обновлено текстов {result.Changed:N0}");

    if (result.SkippedAmbiguous > 0)
    {
        Console.WriteLine($"  {fileName}: пропущено неоднозначных текстов {result.SkippedAmbiguous:N0}");
    }
}

int PatchTranslationDatabase(string dbPath, bool dryRun)
{
#if STEAM_ONLY
    if (patch.KeyTranslations.Count == 0 && glossary.IsEmpty)
#else
    if (patch.KeyTranslations.Count == 0)
#endif
    {
        return 0;
    }

    var changed = 0;
    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = dbPath,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false
    }.ToString();

    using var connection = new SqliteConnection(connectionString);
    connection.Open();

    if (dryRun)
    {
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT text FROM translation WHERE hash = $hash";
        var selectHash = select.Parameters.Add("$hash", SqliteType.Text);

        foreach (var (hash, text) in patch.KeyTranslations)
        {
            selectHash.Value = hash;
            var existing = select.ExecuteScalar() as string;
            if (existing != text)
            {
                changed++;
            }
        }

#if STEAM_ONLY
        {
            using var glossaryScan = connection.CreateCommand();
            glossaryScan.CommandText = "SELECT hash, text FROM translation";
            using var glossaryReader = glossaryScan.ExecuteReader();
            while (glossaryReader.Read())
            {
                var existing = glossaryReader.IsDBNull(1) ? "" : glossaryReader.GetString(1);
                var normalized = glossary.Normalize(existing);
                if (normalized != existing)
                {
                    changed++;
                }
            }
        }
#endif

        return changed;
    }

    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT INTO translation(hash, text)
        VALUES ($hash, $text)
        ON CONFLICT(hash) DO UPDATE SET text = excluded.text
        WHERE translation.text <> excluded.text
        """;
    var hashParam = command.Parameters.Add("$hash", SqliteType.Text);
    var textParam = command.Parameters.Add("$text", SqliteType.Text);

    foreach (var (hash, text) in patch.KeyTranslations)
    {
        hashParam.Value = hash;
        textParam.Value = text;
        changed += command.ExecuteNonQuery();
    }

#if STEAM_ONLY
    {
        using var glossaryScan = connection.CreateCommand();
        glossaryScan.Transaction = transaction;
        glossaryScan.CommandText = "SELECT hash, text FROM translation";

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE translation
            SET text = $text
            WHERE hash = $hash AND text <> $text
            """;
        var updateHash = update.Parameters.Add("$hash", SqliteType.Text);
        var updateText = update.Parameters.Add("$text", SqliteType.Text);

        using var glossaryReader = glossaryScan.ExecuteReader();
        while (glossaryReader.Read())
        {
            var hash = glossaryReader.GetString(0);
            var existing = glossaryReader.IsDBNull(1) ? "" : glossaryReader.GetString(1);
            var normalized = glossary.Normalize(existing);
            if (normalized == existing)
            {
                continue;
            }

            updateHash.Value = hash;
            updateText.Value = normalized;
            changed += update.ExecuteNonQuery();
        }
    }
#endif

    transaction.Commit();
    return changed;
}

JsonPatchResult PatchJsonTextByKey(string path, bool dryRun, bool skipAmbiguousKeys)
{
    var json = File.ReadAllText(path);
    var root = JsonNode.Parse(json);
    if (root is null)
    {
        return new JsonPatchResult(0, 0);
    }

    var ambiguousKeys = skipAmbiguousKeys && !patch.HasExactTranslations
        ? FindAmbiguousPatchKeys(root)
        : new HashSet<string>();
    var changed = 0;
    var skippedAmbiguous = 0;
    PatchNode(root, ambiguousKeys, ref changed, ref skippedAmbiguous);

    if (changed > 0)
    {
        if (!dryRun)
        {
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = false,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        }
    }

    return new JsonPatchResult(changed, skippedAmbiguous);
}

void PatchNode(JsonNode node, HashSet<string> ambiguousKeys, ref int changed, ref int skippedAmbiguous)
{
    if (node is JsonObject obj)
    {
        if (IsKeyTextNode(obj))
        {
            var keyNode = obj["Key"]!;
            var textNode = obj["Text"]!;
            var key = keyNode.GetValue<string>();
            var current = textNode.GetValue<string>();

            var hasTranslation = strictExact && patch.HasExactTranslations
                ? patch.TryTranslateExact(key, current, out var translated)
                : patch.TryTranslate(key, current, out translated);

            if (hasTranslation && translated != current)
            {
                if (ambiguousKeys.Contains(key))
                {
                    skippedAmbiguous++;
                }
                else
                {
                    obj["Text"] = translated;
                    changed++;
                }
            }
        }
        else if (IsTooltipTextNode(obj))
        {
            PatchTooltipNode(obj, ref changed);
        }

        foreach (var child in obj.ToList())
        {
            if (child.Value is not null)
            {
                PatchNode(child.Value, ambiguousKeys, ref changed, ref skippedAmbiguous);
            }
        }
    }
    else if (node is JsonArray array)
    {
        foreach (var child in array)
        {
            if (child is not null)
            {
                PatchNode(child, ambiguousKeys, ref changed, ref skippedAmbiguous);
            }
        }
    }
}

void PatchTooltipNode(JsonObject obj, ref int changed)
{
    var id = obj["Id"]!.GetValue<string>();
    PatchTooltipProperty(obj, id, "Tag", ref changed);
    PatchTooltipProperty(obj, id, "Keyword", ref changed);
}

void PatchTooltipProperty(JsonObject obj, string id, string propertyName, ref int changed)
{
    if (!obj.TryGetPropertyValue(propertyName, out var textNode)
        || textNode?.GetValueKind() != JsonValueKind.String)
    {
        return;
    }

    var current = textNode.GetValue<string>();
    if (string.IsNullOrEmpty(current))
    {
        return;
    }

    var hasTranslation = patch.TryTranslate(id, current, out var translated);
#if STEAM_ONLY
    if (!hasTranslation)
    {
        translated = glossary.Normalize(current);
        hasTranslation = translated != current;
    }
#endif

    if (hasTranslation && translated != current)
    {
        obj[propertyName] = translated;
        changed++;
    }
}

bool IsKeyTextNode(JsonObject obj)
{
    return obj.TryGetPropertyValue("Key", out var keyNode)
        && obj.TryGetPropertyValue("Text", out var textNode)
        && keyNode?.GetValueKind() == JsonValueKind.String
        && textNode?.GetValueKind() == JsonValueKind.String;
}

bool IsTooltipTextNode(JsonObject obj)
{
    return obj.TryGetPropertyValue("Id", out var idNode)
        && idNode?.GetValueKind() == JsonValueKind.String
        && (IsStringProperty(obj, "Tag") || IsStringProperty(obj, "Keyword"));
}

bool IsStringProperty(JsonObject obj, string propertyName)
{
    return obj.TryGetPropertyValue(propertyName, out var valueNode)
        && valueNode?.GetValueKind() == JsonValueKind.String;
}

HashSet<string> FindAmbiguousPatchKeys(JsonNode root)
{
    var textsByKey = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    CollectKeyTexts(root, textsByKey);

    return textsByKey
        .Where(pair => patch.KeyTranslations.ContainsKey(pair.Key) && pair.Value.Count > 1)
        .Select(pair => pair.Key)
        .ToHashSet(StringComparer.Ordinal);
}

void CollectKeyTexts(JsonNode? node, Dictionary<string, HashSet<string>> textsByKey)
{
    if (node is JsonObject obj)
    {
        if (obj.TryGetPropertyValue("Key", out var keyNode)
            && obj.TryGetPropertyValue("Text", out var textNode)
            && keyNode?.GetValueKind() == JsonValueKind.String
            && textNode?.GetValueKind() == JsonValueKind.String)
        {
            var key = keyNode.GetValue<string>();
            var text = textNode.GetValue<string>();
            if (!textsByKey.TryGetValue(key, out var texts))
            {
                texts = new HashSet<string>(StringComparer.Ordinal);
                textsByKey[key] = texts;
            }

            texts.Add(text);
        }

        foreach (var child in obj)
        {
            CollectKeyTexts(child.Value, textsByKey);
        }
    }
    else if (node is JsonArray array)
    {
        foreach (var child in array)
        {
            CollectKeyTexts(child, textsByKey);
        }
    }
}

bool ValidateTranslationDatabase(string dbPath, out string reason)
{
    try
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        using var table = connection.CreateCommand();
        table.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'translation'";
        if (Convert.ToInt32(table.ExecuteScalar()) != 1)
        {
            reason = "нет таблицы translation";
            return false;
        }

        using var columns = connection.CreateCommand();
        columns.CommandText = "PRAGMA table_info(translation)";
        using var reader = columns.ExecuteReader();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            names.Add(reader.GetString(1));
        }

        if (!names.Contains("hash") || !names.Contains("text"))
        {
            reason = "неожиданная структура таблицы translation";
            return false;
        }

        reason = "";
        return true;
    }
    catch (Exception ex)
    {
        reason = ex.Message;
        return false;
    }
}

bool ValidatePatchableJson(string path, out string reason)
{
    try
    {
        var root = JsonNode.Parse(File.ReadAllText(path));
        if (root is not JsonObject obj)
        {
            reason = "ожидался JSON-объект верхнего уровня";
            return false;
        }

        if (!obj.Any(kvp => System.Text.RegularExpressions.Regex.IsMatch(kvp.Key, @"^\d+\.\d+")))
        {
            reason = "версия данных не проверена";
            return false;
        }

        var textNodeCount = 0;
        CountTextNodes(root, ref textNodeCount);
        if (textNodeCount == 0)
        {
            reason = "не найдены переводимые узлы Key/Text или Id/Tag";
            return false;
        }

        reason = "";
        return true;
    }
    catch (Exception ex)
    {
        reason = ex.Message;
        return false;
    }
}

void CountTextNodes(JsonNode? node, ref int count)
{
    if (node is JsonObject obj)
    {
        if (IsKeyTextNode(obj))
        {
            count++;
        }
        else if (IsTooltipTextNode(obj))
        {
            count++;
        }

        foreach (var child in obj)
        {
            CountTextNodes(child.Value, ref count);
        }
    }
    else if (node is JsonArray array)
    {
        foreach (var child in array)
        {
            CountTextNodes(child, ref count);
        }
    }
}

void UpdateManifestIfExists(string manifestPath, string root, bool dryRun)
{
    if (!File.Exists(manifestPath))
    {
        return;
    }

    JsonNode? manifest;
    try
    {
        manifest = JsonNode.Parse(File.ReadAllText(manifestPath));
    }
    catch
    {
        Console.WriteLine($"  {Path.GetFileName(manifestPath)}: не удалось прочитать.");
        return;
    }

    if (manifest is null)
    {
        return;
    }

    // manifest.json maps file-name -> {"ETag": "<md5>"}. The ETag is the
    // value the game forwards to the Tempo Storm CDN in `If-None-Match` on
    // each launch; if CDN's current ETag matches, server returns 304 and the
    // game keeps the local file untouched. Two distinct cases:
    //
    //  * Files the game never re-downloads (cards/tooltips/challenges/...):
    //    safe to update the ETag to our patched file's MD5. The game uses
    //    the ETag only for its own integrity check, not for CDN gating.
    //
    //  * Files the game ALWAYS conditional-GETs on launch (GameData.db, the
    //    *.bytes translation databases): if we replace their ETag with our
    //    patched MD5, the CDN sees an unknown ETag and sends a fresh
    //    English copy with 200, wiping the patch. We MUST keep the original
    //    CDN ETag for these so the conditional GET returns 304.
    //
    //    GameData's ETag in manifest is the MD5 of the ZIP the CDN serves,
    //    not the MD5 of the extracted .db — recomputing it from our patched
    //    .db would never match the server. Same logic for the *.bytes files
    //    (their ETag is the MD5 of the CDN payload, not of the local file
    //    after we've rewritten translation rows in-place).
    var preserveCdnEtag = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "GameData", "GameData.db",
        "de-DE", "de-DE.bytes", "es-ES", "es-ES.bytes", "it-IT", "it-IT.bytes",
        "ko-KR", "ko-KR.bytes", "pt-BR", "pt-BR.bytes", "ru-RU", "ru-RU.bytes",
        "tr-TR", "tr-TR.bytes", "zh-CN", "zh-CN.bytes"
    };

    var changed = false;
    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
    {
        var name = Path.GetFileName(file);
        var nameWithoutExtension = Path.GetFileNameWithoutExtension(name);
        if (preserveCdnEtag.Contains(name) || preserveCdnEtag.Contains(nameWithoutExtension))
        {
            continue;
        }
        var md5 = ComputeMd5(file);
        UpdateManifestNode(manifest, name, md5, ref changed);

        if (!string.Equals(name, nameWithoutExtension, StringComparison.Ordinal))
        {
            UpdateManifestNode(manifest, nameWithoutExtension, md5, ref changed);
        }
    }

    if (changed)
    {
        if (!dryRun)
        {
            File.WriteAllText(manifestPath, manifest.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = false,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        }

        Console.WriteLine(dryRun
            ? $"  {Path.GetFileName(manifestPath)}: будут обновлены хэши"
            : $"  {Path.GetFileName(manifestPath)}: обновлены хэши.");
    }
}

void UpdateManifestNode(JsonNode node, string fileName, string md5, ref bool changed)
{
    if (node is JsonObject obj)
    {
        if (obj.TryGetPropertyValue(fileName, out var byName) && byName is JsonObject byNameObj)
        {
            byNameObj["ETag"] = md5;
            changed = true;
        }

        if (obj.TryGetPropertyValue("Name", out var nameNode)
            && nameNode?.GetValueKind() == JsonValueKind.String
            && nameNode.GetValue<string>().Equals(fileName, StringComparison.OrdinalIgnoreCase))
        {
            obj["ETag"] = md5;
            changed = true;
        }

        foreach (var child in obj)
        {
            if (child.Value is not null)
            {
                UpdateManifestNode(child.Value, fileName, md5, ref changed);
            }
        }
    }
    else if (node is JsonArray array)
    {
        foreach (var child in array)
        {
            if (child is not null)
            {
                UpdateManifestNode(child, fileName, md5, ref changed);
            }
        }
    }
}

void RestoreAll()
{
    if (OperatingSystem.IsMacOS() && !EnsureGameClosed()) return;
    var targets = GetInstallTargets().Where(t => Directory.Exists(t.Root)).ToList();

    if (OperatingSystem.IsMacOS() && explicitCachePath is null && targets.Count > 1)
    {
        Console.WriteLine("Найдено несколько игровых кэшей. Укажите нужный через пункт 6 или --cache-path.");
        foreach (var target in targets) Console.WriteLine($"  {target.Root}");
        return;
    }

    if (targets.Count == 0)
    {
        Console.WriteLine("Не найдено ни одного пути для восстановления.");
        return;
    }

    Console.WriteLine();
    Console.WriteLine("Восстановление последнего бэкапа...");

    foreach (var target in targets)
    {
        var backupRoot = Path.Combine(target.Root, BackupDirName);
        if (!Directory.Exists(backupRoot))
        {
            Console.WriteLine($"[{target.Name}] бэкапов нет.");
            continue;
        }

        var latest = Directory.GetDirectories(backupRoot)
            .OrderByDescending(Path.GetFileName)
            .FirstOrDefault();

        if (latest is null)
        {
            Console.WriteLine($"[{target.Name}] бэкапов нет.");
            continue;
        }

        Console.WriteLine($"[{target.Name}] {Path.GetFileName(latest)}");

        foreach (var backupFile in Directory.EnumerateFiles(latest, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(latest, backupFile);
            if (relative == ".rus-created-translation.json") continue;
            var destination = Path.Combine(target.Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(backupFile, destination, overwrite: true);
            Console.WriteLine($"  RESTORE {relative}");
        }
        if (OperatingSystem.IsMacOS()) RestoreCreatedTranslation(target.Root, latest);
    }

    Console.WriteLine();
    Console.WriteLine("Восстановление завершено.");
}

void RecordCreatedTranslation(string root, string path, string stamp)
{
    var backup = Path.Combine(root, BackupDirName, stamp);
    Directory.CreateDirectory(backup);
    var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    File.WriteAllText(Path.Combine(backup, ".rus-created-translation.json"),
        JsonSerializer.Serialize(new Dictionary<string, string> { ["sha256"] = digest }));
}

void RestoreCreatedTranslation(string root, string backup)
{
    var marker = Path.Combine(backup, ".rus-created-translation.json");
    var path = Path.Combine(root, "translations", "ru-RU.bytes");
    if (!File.Exists(marker) || !File.Exists(path)) return;
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(marker));
        var expected = doc.RootElement.GetProperty("sha256").GetString();
        var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        if (expected == actual)
        {
            File.Delete(path);
            Console.WriteLine("  RESTORE: удалена созданная патчером база ru-RU.bytes");
        }
        else Console.WriteLine("  ru-RU.bytes изменилась после установки и сохранена.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
    {
        Console.WriteLine("  Не удалось проверить созданную базу ru-RU.bytes; она сохранена.");
    }
}

void PrintTargets()
{
    Console.WriteLine();
    foreach (var target in GetInstallTargets())
    {
        var state = Directory.Exists(target.Root) ? "найдено" : "не найдено";
        Console.WriteLine($"{target.Name}: {state}");
        Console.WriteLine(target.Root);
        Console.WriteLine();
    }
}

void VerifyPatch()
{
    Console.WriteLine();
    Console.WriteLine("Проверка встроенного патча:");
    Console.WriteLine($"Название: {patch.Name}");
    Console.WriteLine($"Язык: {patch.Language}");
    Console.WriteLine($"Формат: {patch.Format}");
    Console.WriteLine($"Строк перевода: {patch.TranslationCount:N0}");
}

IEnumerable<InstallTarget> GetInstallTargets()
{
    if (!string.IsNullOrWhiteSpace(explicitCachePath))
    {
        yield return new InstallTarget("Указанный кэш", explicitCachePath, TargetKind.Cache);
        yield break;
    }
    var cacheRoots = FindCacheRoots().ToList();
    if (cacheRoots.Count == 0)
    {
        cacheRoots.Add(OperatingSystem.IsMacOS() ? Path.Combine(macCacheRoots[0], "prod", "cache") : cacheRoot);
    }

    foreach (var cachePath in cacheRoots)
    {
        var name = OperatingSystem.IsMacOS() ? "Кэш macOS" : string.Equals(cachePath, cacheRoot, StringComparison.OrdinalIgnoreCase)
            ? "Общий кэш LocalLow"
            : "Кэш LocalLow";
        yield return new InstallTarget(name, cachePath, TargetKind.Cache);
    }

    if (!OperatingSystem.IsMacOS() && !steamOnly && Directory.Exists(launcherStreamingAssets))
    {
        yield return new InstallTarget("Tempo Launcher", launcherStreamingAssets, TargetKind.StreamingAssets);
    }

    if (!tempoOnly)
    {
        foreach (var steamPath in steamStreamingAssets)
        {
            yield return new InstallTarget("Steam", steamPath, TargetKind.StreamingAssets);
        }
    }
}

IEnumerable<string> FindCacheRoots()
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    if (OperatingSystem.IsMacOS())
    {
        foreach (var gameRoot in macCacheRoots)
        {
            if (!Directory.Exists(gameRoot)) continue;
            IEnumerable<string> directories;
            try { directories = Directory.GetDirectories(gameRoot, "cache", SearchOption.AllDirectories); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var candidate in directories.Prepend(gameRoot))
            {
                if (IsIgnoredCachePath(candidate) || !LooksLikeGameCache(candidate)) continue;
                var fullPath = Path.GetFullPath(candidate);
                if (seen.Add(fullPath)) yield return fullPath;
            }
        }
        yield break;
    }
    if (Directory.Exists(cacheRoot) && seen.Add(Path.GetFullPath(cacheRoot)))
    {
        yield return cacheRoot;
    }

    var bazaarLocalLowRoot = Path.Combine(localLow, "Tempo Storm", "The Bazaar");
    if (!Directory.Exists(bazaarLocalLowRoot))
    {
        yield break;
    }

    List<string> candidates;
    try
    {
        candidates = Directory.EnumerateDirectories(bazaarLocalLowRoot, "cache", SearchOption.AllDirectories)
            .ToList();
    }
    catch
    {
        yield break;
    }

    foreach (var candidate in candidates.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
    {
        if (IsIgnoredCachePath(candidate) || !LooksLikeGameCache(candidate))
        {
            continue;
        }

        var fullPath = Path.GetFullPath(candidate);
        if (seen.Add(fullPath))
        {
            yield return fullPath;
        }
    }
}

bool LooksLikeGameCache(string path)
{
    return Directory.Exists(path)
        && (File.Exists(Path.Combine(path, "GameData.db"))
            || File.Exists(Path.Combine(path, "GameData.db.zip"))
            || File.Exists(Path.Combine(path, "manifest.json"))
            || File.Exists(Path.Combine(path, "cards.json"))
            || Directory.Exists(Path.Combine(path, "translations")));
}

bool IsIgnoredCachePath(string path)
{
    var normalized = path.Replace('/', Path.DirectorySeparatorChar);
    return normalized.Contains($"{Path.DirectorySeparatorChar}{BackupDirName}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || normalized.Contains($"{Path.DirectorySeparatorChar}backup_before", StringComparison.OrdinalIgnoreCase)
        || normalized.Contains($"{Path.DirectorySeparatorChar}ru_work{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
}

void BackupExistingFile(string root, string destination, string stamp)
{
    if (!File.Exists(destination))
    {
        return;
    }

    var relative = Path.GetRelativePath(root, destination);
    var backup = Path.Combine(root, BackupDirName, stamp, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);

    if (!File.Exists(backup))
    {
        File.Copy(destination, backup, overwrite: false);
    }
}

PatchCatalog LoadPatch(string resourceName = PatchResourceName, PatchCatalog? basePatch = null)
{
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
        ?? throw new InvalidOperationException($"Patch resource not found: {resourceName}");

    using var document = JsonDocument.Parse(stream);
    var root = document.RootElement;
    var format = root.GetProperty("format").GetInt32();
    var name = root.GetProperty("name").GetString() ?? "Translation Patch";
    var language = root.GetProperty("language").GetString() ?? "ru-RU";

    if (format == 1)
    {
        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in root.GetProperty("translations").EnumerateObject())
        {
            translations[property.Name] = property.Value.GetString() ?? "";
        }

        if (translations.Count == 0)
        {
            throw new InvalidOperationException("Translation patch is empty.");
        }

        var patch = PatchCatalog.FromKeyTranslations(format, name, language, translations);
        return basePatch is null ? patch : PatchCatalog.Merge(basePatch, patch);
    }

    if (format == 2)
    {
        var keyTranslations = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("keyTranslations", out var keyTranslationsNode))
        {
            foreach (var property in keyTranslationsNode.EnumerateObject())
            {
                keyTranslations[property.Name] = property.Value.GetString() ?? "";
            }
        }

        var translations = new Dictionary<(string Key, string SourceText), string>();
        foreach (var item in root.GetProperty("translations").EnumerateArray())
        {
            var key = item.GetProperty("key").GetString();
            var sourceText = item.GetProperty("sourceText").GetString();
            var translatedText = item.GetProperty("translatedText").GetString();
            if (string.IsNullOrEmpty(key) || sourceText is null || translatedText is null)
            {
                continue;
            }

            translations[(key, sourceText)] = translatedText;
        }

        if (translations.Count == 0 && keyTranslations.Count == 0)
        {
            throw new InvalidOperationException("Translation patch is empty.");
        }

        var patch = PatchCatalog.FromExactTranslations(format, name, language, keyTranslations, translations);
        return basePatch is null ? patch : PatchCatalog.Merge(basePatch, patch);
    }

    throw new InvalidOperationException($"Unsupported patch format: {format}");
}

#if STEAM_ONLY
GlossaryCatalog LoadGlossary()
{
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(GlossaryResourceName)
        ?? throw new InvalidOperationException($"Glossary resource not found: {GlossaryResourceName}");

    using var document = JsonDocument.Parse(stream);
    var replacements = new List<KeyValuePair<string, string>>();

    if (document.RootElement.TryGetProperty("replacements", out var replacementsNode))
    {
        if (replacementsNode.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in replacementsNode.EnumerateObject())
            {
                var from = property.Name;
                var to = property.Value.GetString() ?? "";
                if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to))
                {
                    replacements.Add(new KeyValuePair<string, string>(from, to));
                }
            }
        }
        else if (replacementsNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in replacementsNode.EnumerateArray())
            {
                var from = item.GetProperty("from").GetString() ?? "";
                var to = item.GetProperty("to").GetString() ?? "";
                if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to))
                {
                    replacements.Add(new KeyValuePair<string, string>(from, to));
                }
            }
        }
    }

    if (replacements.Count == 0)
    {
        throw new InvalidOperationException("Glossary replacements are empty.");
    }

    return new GlossaryCatalog(replacements);
}
#endif

string ComputeMd5(string path)
{
    using var md5 = MD5.Create();
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    return Convert.ToHexString(md5.ComputeHash(stream)).ToLowerInvariant();
}

IEnumerable<string> FindSteamStreamingAssets()
{
    foreach (var library in FindSteamLibraries().Distinct(StringComparer.OrdinalIgnoreCase))
    {
        var candidate = Path.Combine(
            library,
            "steamapps",
            "common",
            "The Bazaar",
            "TheBazaar_Data",
            "StreamingAssets");

        if (Directory.Exists(candidate))
        {
            yield return candidate;
        }
    }
}

IEnumerable<string> FindSteamLibraries()
{
    var steamPath = GetSteamPathFromRegistry();
    if (!string.IsNullOrWhiteSpace(steamPath))
    {
        yield return steamPath;

        var libraryFolders = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(libraryFolders))
        {
            foreach (var path in ParseSteamLibraryFolders(libraryFolders))
            {
                yield return path;
            }
        }
    }

    foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
    {
        foreach (var candidate in new[]
        {
            Path.Combine(drive.RootDirectory.FullName, "SteamLibrary"),
            Path.Combine(drive.RootDirectory.FullName, "Program Files (x86)", "Steam"),
            Path.Combine(drive.RootDirectory.FullName, "Program Files", "Steam")
        })
        {
            if (Directory.Exists(Path.Combine(candidate, "steamapps")))
            {
                yield return candidate;
            }
        }
    }
}

string? GetSteamPathFromRegistry()
{
    foreach (var keyName in new[]
    {
        @"HKEY_CURRENT_USER\Software\Valve\Steam",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam"
    })
    {
        var value = Registry.GetValue(keyName, "SteamPath", null)
            ?? Registry.GetValue(keyName, "InstallPath", null);

        if (value is string path && Directory.Exists(path))
        {
            return path.Replace('/', Path.DirectorySeparatorChar);
        }
    }

    return null;
}

IEnumerable<string> ParseSteamLibraryFolders(string vdfPath)
{
    foreach (var line in File.ReadLines(vdfPath))
    {
        var trimmed = line.Trim();
        if (!trimmed.Contains("\"path\"", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        var parts = trimmed.Split('"', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            var path = parts[^1].Replace(@"\\", @"\");
            if (Directory.Exists(path))
            {
                yield return path;
            }
        }
    }
}

void Pause()
{
    Console.WriteLine();
    Console.Write("Нажмите Enter...");
    Console.ReadLine();
}

record InstallTarget(string Name, string Root, TargetKind Kind);
record JsonPatchResult(int Changed, int SkippedAmbiguous);

sealed class PatchCatalog
{
    readonly Dictionary<string, string> keyTranslations;
    readonly Dictionary<(string Key, string SourceText), string> exactTranslations;

    PatchCatalog(
        int format,
        string name,
        string language,
        Dictionary<string, string> keyTranslations,
        Dictionary<(string Key, string SourceText), string> exactTranslations)
    {
        Format = format;
        Name = name;
        Language = language;
        this.keyTranslations = keyTranslations;
        this.exactTranslations = exactTranslations;
    }

    public int Format { get; }
    public string Name { get; }
    public string Language { get; }
    public int TranslationCount => Math.Max(exactTranslations.Count, keyTranslations.Count);
    public bool HasExactTranslations => exactTranslations.Count > 0;
    public IReadOnlyDictionary<string, string> KeyTranslations => keyTranslations;

    public bool TryTranslate(string key, string sourceText, out string translated)
    {
        if (exactTranslations.TryGetValue((key, sourceText), out translated!))
        {
            return true;
        }

        return keyTranslations.TryGetValue(key, out translated!);
    }

    public bool TryTranslateExact(string key, string sourceText, out string translated)
    {
        return exactTranslations.TryGetValue((key, sourceText), out translated!);
    }

    public static PatchCatalog FromKeyTranslations(
        int format,
        string name,
        string language,
        Dictionary<string, string> keyTranslations)
    {
        return new PatchCatalog(
            format,
            name,
            language,
            keyTranslations,
            new Dictionary<(string Key, string SourceText), string>());
    }

    public static PatchCatalog FromExactTranslations(
        int format,
        string name,
        string language,
        Dictionary<string, string> keyTranslations,
        Dictionary<(string Key, string SourceText), string> exactTranslations)
    {
        return new PatchCatalog(
            format,
            name,
            language,
            keyTranslations,
            exactTranslations);
    }

    public static PatchCatalog Merge(PatchCatalog basePatch, PatchCatalog overridePatch)
    {
        var keyTranslations = new Dictionary<string, string>(basePatch.keyTranslations, StringComparer.Ordinal);
        foreach (var pair in overridePatch.keyTranslations)
        {
            keyTranslations[pair.Key] = pair.Value;
        }

        var exactTranslations = new Dictionary<(string Key, string SourceText), string>(basePatch.exactTranslations);
        foreach (var pair in overridePatch.exactTranslations)
        {
            exactTranslations[pair.Key] = pair.Value;
        }

        return new PatchCatalog(
            Math.Max(basePatch.Format, overridePatch.Format),
            overridePatch.Name,
            overridePatch.Language,
            keyTranslations,
            exactTranslations);
    }

    public static PatchCatalog Normalize(PatchCatalog patch, Func<string, string> normalize)
    {
        var keyTranslations = new Dictionary<string, string>(patch.keyTranslations.Count, StringComparer.Ordinal);
        foreach (var pair in patch.keyTranslations)
        {
            keyTranslations[pair.Key] = normalize(pair.Value);
        }

        var exactTranslations = new Dictionary<(string Key, string SourceText), string>(patch.exactTranslations.Count);
        foreach (var pair in patch.exactTranslations)
        {
            exactTranslations[pair.Key] = normalize(pair.Value);
        }

        return new PatchCatalog(
            patch.Format,
            patch.Name,
            patch.Language,
            keyTranslations,
            exactTranslations);
    }
}

sealed class GlossaryCatalog
{
    readonly List<KeyValuePair<string, string>> replacements;

    public GlossaryCatalog(IEnumerable<KeyValuePair<string, string>> replacements)
    {
        this.replacements = replacements
            .OrderByDescending(static pair => pair.Key.Length)
            .ToList();
    }

    public bool IsEmpty => replacements.Count == 0;

    public string Normalize(string text)
    {
        var result = text;
        foreach (var pair in replacements)
        {
            result = result.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        }

        return result;
    }
}

enum TargetKind
{
    Cache,
    StreamingAssets
}
