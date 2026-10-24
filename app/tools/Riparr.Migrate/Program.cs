using Microsoft.Data.Sqlite;
using Riparr.Migrate;

// riparr-migrate: move a Riparr data folder to a new host (the Windows laptop's Riparr to the Unraid container,
// with the drives staying behind on a Riparr Agent).
//
//   riparr-migrate --data <folder> --out <folder> --map "<old prefix>=<new prefix>" [--map …] [--dry-run]
//
// The data folder is copied to --out (the original is never touched; stop Riparr first so its databases are
// quiet), then every text value in the copy's databases that starts with an old prefix, including paths inside
// the JSON Riparr stores, is rewritten to the new one. Windows paths no map covered are listed at the end, so a
// missing --map shows up before the new server starts. --dry-run reports without copying or changing anything.

var data = Arg("--data");
var output = Arg("--out");
var maps = Args("--map").Select(PathRemap.ParseMap).ToList();
var dryRun = args.Contains("--dry-run");

if (data is null || (output is null && !dryRun) || maps.Count == 0)
{
    Console.Error.WriteLine("""
        Usage: riparr-migrate --data <folder> --out <folder> --map "<old>=<new>" [--map ...] [--dry-run]

          --data     Riparr's data folder (holds riparr-releases.db, riparr-settings.db, covers/)
          --out      where to put the migrated copy (must not exist yet, or be empty)
          --map      a path prefix on the old host and what it is on the new one, e.g.
                       --map "\\192.168.1.125\makemkv\riparr=/media/riparr"
                       --map "C:\Temp\rips\_identify=/media/riparr/_identify"
          --dry-run  report what would change; copy and change nothing
        """);
    return 2;
}

if (!Directory.Exists(data))
{
    Console.Error.WriteLine($"No data folder at {data}");
    return 1;
}

var remap = new PathRemap(maps);
var target = data;
if (!dryRun)
{
    if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output!).Any())
    {
        Console.Error.WriteLine($"{output} isn't empty. Pick a new folder.");
        return 1;
    }
    Copy(data, output!);
    target = output!;
    Console.WriteLine($"Copied {data} to {output}");
}

var total = 0;
var leftovers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var db in Directory.EnumerateFiles(target, "*.db"))
{
    var mode = dryRun ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite;
    using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = mode, Pooling = false }.ToString());
    conn.Open();
    using var tx = dryRun ? null : conn.BeginTransaction();

    foreach (var table in Tables(conn))
    {
        foreach (var column in Columns(conn, table))
        {
            var updates = new List<(long RowId, string Value)>();
            var count = 0;
            using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = $"SELECT rowid, \"{column}\" FROM \"{table}\" WHERE typeof(\"{column}\") = 'text';";
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    var (value, changed) = remap.Rewrite(reader.GetString(1));
                    foreach (var left in PathRemap.WindowsPaths(value)) leftovers.Add(left);
                    if (changed == 0) continue;
                    count += changed;
                    updates.Add((reader.GetInt64(0), value));
                }
            }
            if (count == 0) continue;

            Console.WriteLine($"  {Path.GetFileName(db)} {table}.{column}: {count} path(s) in {updates.Count} row(s)");
            total += count;
            if (dryRun) continue;
            foreach (var (rowId, value) in updates)
            {
                using var write = conn.CreateCommand();
                write.Transaction = tx;
                write.CommandText = $"UPDATE \"{table}\" SET \"{column}\" = $value WHERE rowid = $rowid;";
                write.Parameters.AddWithValue("$value", value);
                write.Parameters.AddWithValue("$rowid", rowId);
                write.ExecuteNonQuery();
            }
        }
    }
    tx?.Commit();
}

Console.WriteLine(dryRun ? $"Would rewrite {total} path(s)." : $"Rewrote {total} path(s).");
if (leftovers.Count > 0)
{
    Console.WriteLine();
    Console.WriteLine($"{leftovers.Count} Windows path(s) no --map covers (add a map, or check they don't matter):");
    foreach (var left in leftovers.Take(40)) Console.WriteLine($"  {left}");
    if (leftovers.Count > 40) Console.WriteLine($"  … and {leftovers.Count - 40} more");
}
return 0;

string? Arg(string name)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}

IEnumerable<string> Args(string name)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] == name) yield return args[i + 1];
}

static List<string> Tables(SqliteConnection conn)
{
    using var cmd = conn.CreateCommand();
    // Tables declared WITHOUT ROWID can't be updated by rowid; Riparr has none.
    cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND sql NOT LIKE '%WITHOUT ROWID%';";
    using var reader = cmd.ExecuteReader();
    var tables = new List<string>();
    while (reader.Read()) tables.Add(reader.GetString(0));
    return tables;
}

static List<string> Columns(SqliteConnection conn, string table)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
    using var reader = cmd.ExecuteReader();
    var columns = new List<string>();
    while (reader.Read()) columns.Add(reader.GetString(1));
    return columns;
}

static void Copy(string from, string to)
{
    Directory.CreateDirectory(to);
    foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
}
