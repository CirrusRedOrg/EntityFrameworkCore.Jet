using System.Data.OleDb;
using LibRed;
using LibRed.Catalog;
using Xunit;

namespace LibRed.Engine.Tests;

// A column's properties sit in an LvProp block whose owner names the column, and an owner need not be spelt as the
// table stores the name. DAO builds the table, one column's owner is respelt in its blob, and ACE and LibRed each run
// the same statements on a copy. A row write finds DefaultValue, Required and AllowZeroLength by the database's
// collation with trailing spaces counted (case, width, kana type and ß for ss fold; a long s and a space at the end do
// not); a calculated column's Expression, and ALTER COLUMN, DROP COLUMN and a rename, find the block by ACE's case
// table (case folds, width and a long s do not), and keep its owner's spelling.
[Collection(AceCollection.Name)]
public class ColumnPropertyOwnerAccessTests
{
    private static readonly string[] Inserts =
    [
        "INSERT INTO T (K) VALUES (1)",               // DefaultValue
        "INSERT INTO T (K, Szxcol) VALUES (2, NULL)", // Required
        "INSERT INTO T (K, Szxcol) VALUES (3, '')",   // AllowZeroLength
        "INSERT INTO T (K, Szxcol) VALUES (4, 'ok')",
    ];

    [Theory]
    [InlineData("Szxcol", "szxcol")]          // case
    [InlineData("Szxcol", "Ｓzxcol")]     // full width
    [InlineData("Szxcol", "ſzxcol")]     // long s
    [InlineData("Szxcol", "Rzxcol")]          // another name
    [InlineData("Szxcol", "Szxcol ")]         // a space more at the end
    [InlineData("Sszx", "ßzx")]          // ß for ss
    [InlineData("カナ", "かな")] // hiragana for katakana
    [InlineData("Tsp ", "Tsp")]               // a space fewer at the end
    [InlineData("Szxcal", "szxcal")]
    [InlineData("Szxcal", "Ｓzxcal")]
    public void An_owner_spelt_unlike_its_column_is_found_where_ACE_finds_it(string owner, string respelt)
    {
        // Only the Microsoft 365 runtime counts a trailing space, as LibRed does; only it has DATETIME2, which tells it
        // from ACE 2010 and the 2016 redistributable.
        if (owner.TrimEnd() == respelt.TrimEnd())
            Assert.SkipUnless(
                AceTestDatabase.SupportsColumnType(Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb"), "DATETIME2"),
                "This ACE finds a property's owner whatever its trailing spaces; the Microsoft 365 runtime counts them.");

        string origin = TemporaryDatabase.CreatePath("owner-origin-");
        var paths = new List<string> { origin };
        string Copy(string prefix)
        {
            string path = TemporaryDatabase.CreatePath(prefix);
            paths.Add(path);
            File.Copy(origin, path);
            return path;
        }
        try
        {
            Build(origin);
            Respell(origin, owner, respelt);

            string ace = Copy("owner-ace-"), libred = Copy("owner-libred-");
            foreach (string sql in Inserts)
                Assert.True(Ace(ace, sql) is null == LibRed(libred, sql) is null, sql);
            Assert.Equal(AceRows(ace), LibRedRows(libred));

            foreach (string sql in (string[])["ALTER TABLE T ALTER COLUMN Szxcol SET DEFAULT 'two'",
                         "ALTER TABLE T ALTER COLUMN Szxcol DROP DEFAULT", "ALTER TABLE T DROP COLUMN Szxcol"])
            {
                string aceDdl = Copy("owner-ace-ddl-"), libredDdl = Copy("owner-libred-ddl-");
                Assert.True(Ace(aceDdl, sql) is null == LibRed(libredDdl, sql) is null, sql);
                Assert.Equal(Owners(aceDdl), Owners(libredDdl));
            }

            string aceRename = Copy("owner-ace-rename-"), libredRename = Copy("owner-libred-rename-");
            Assert.True(DaoRename(aceRename) is null == LibRed(libredRename, "ALTER TABLE T RENAME COLUMN Szxcol TO Szxnew") is null);
            Assert.Equal(Owners(aceRename), Owners(libredRename));
        }
        finally
        {
            foreach (string path in paths) TemporaryDatabase.Delete(path);
        }
    }

    // A Required without the DDL flag, and two blocks naming one column each holding Required: ACE's NOT NULL and
    // DAO's Field.Required = False against LibRed's NOT NULL and NULL. NOT NULL sets a flagless Required to 1 with the
    // flag; Required = False sets the first Required to 0 and leaves the other block's.
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public void A_required_entry_is_set_where_ACE_sets_it(bool value, bool secondBlock, bool notNull)
    {
        string origin = TemporaryDatabase.CreatePath("owner-req-origin-");
        string ace = TemporaryDatabase.CreatePath("owner-req-ace-"), libred = TemporaryDatabase.CreatePath("owner-req-libred-");
        try
        {
            Build(origin);
            Edit(origin, properties =>
            {
                int at = properties.FindIndex(p => p.Owner == "Szxcol" && p.Name == PropertyBlob.RequiredProperty);
                properties[at] = properties[at] with { Value = value ? "1" : "0", RawValue = null, Flags = (byte)(secondBlock ? 1 : 0) };
                if (secondBlock) properties.Add(PropertyBlob.Bool("szxcol", PropertyBlob.RequiredProperty, true));
                return properties;
            });
            File.Copy(origin, ace);
            File.Copy(origin, libred);

            if (notNull) Assert.Null(Ace(ace, "ALTER TABLE T ALTER COLUMN Szxcol TEXT(10) NOT NULL"));
            else Assert.Null(DaoRequiredFalse(ace));
            Assert.Null(LibRed(libred, $"ALTER TABLE T ALTER COLUMN Szxcol TEXT(10) {(notNull ? "NOT NULL" : "NULL")}"));

            Assert.Equal(Owners(ace), Owners(libred));
            Assert.Equal(Ace(ace, "INSERT INTO T (K, Szxcol) VALUES (1, NULL)") is null,
                LibRed(libred, "INSERT INTO T (K, Szxcol) VALUES (1, NULL)") is null);
        }
        finally
        {
            foreach (string path in new[] { origin, ace, libred }) TemporaryDatabase.Delete(path);
        }
    }

    // T: K LONG; Szxcol TEXT(10) with DefaultValue 'dflt' and Required (DAO clears AllowZeroLength); Szxcal = [K]*2;
    // Sszx, カナ and "Tsp " (a name ending in a space) TEXT(10), each with a DefaultValue.
    private static void Build(string path)
    {
        dynamic? engine = AceTestDatabase.CreateDaoEngine();
        Assert.SkipWhen(engine is null, "DAO is not available in this process.");
        dynamic db = engine!.CreateDatabase(path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128);
        try
        {
            dynamic td = db.CreateTableDef("T");
            td.Fields.Append(td.CreateField("K", 4));
            dynamic text = td.CreateField("Szxcol", 10, 10);
            text.DefaultValue = "'dflt'";
            text.Required = true;
            td.Fields.Append(text);
            dynamic calc = td.CreateField("Szxcal", 4);
            calc.Expression = "[K]*2";
            td.Fields.Append(calc);
            foreach ((string name, string value) in new[] { ("Sszx", "'ss'"), ("カナ", "'kana'"), ("Tsp ", "'sp'") })
            {
                dynamic field = td.CreateField(name, 10, 10);
                field.DefaultValue = value;
                td.Fields.Append(field);
            }
            db.TableDefs.Append(td);
        }
        finally { db.Close(); }
        AceTestDatabase.ReleaseAbandonedComObjects();
    }

    // Respells the owner of the column's LvProp block, rewriting T's blob, and not the column itself.
    private static void Respell(string path, string owner, string respelt) => Edit(path, properties =>
    {
        Assert.Contains(properties, p => p.Owner == owner);
        return [.. properties.Select(p => p.Owner == owner && p.Block == 0x0001 ? p with { Owner = respelt } : p)];
    });

    // Rewrites T's LvProp blob through edit.
    private static void Edit(string path, Func<List<PropertyBlob.Property>, List<PropertyBlob.Property>> edit)
    {
        using var db = JetDatabase.Open(path, JetOpenMode.Default);
        var objects = db.OpenTable("MSysObjects");
        int name = objects.Definition.FindColumn("Name")!.Index, lvProp = objects.Definition.FindColumn("LvProp")!.Index;
        var (id, values) = objects.Rows().WithIds().Single(r => (string)r.Values[name]! == "T");
        byte[] blob = (byte[])values[lvProp]!;
        object?[] updated = (object?[])values.Clone();
        updated[lvProp] = PropertyBlob.Write(edit([.. PropertyBlob.Read(blob)]), blob);
        objects.Update(id, updated);
    }

    private static string? Ace(string path, string sql)
    {
        try
        {
            using OleDbConnection connection = AceTestDatabase.Open(path);
            using OleDbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
            return null;
        }
        catch (OleDbException e) { return e.Message; }
        finally { OleDbConnection.ReleaseObjectPool(); }
    }

    private static string? LibRed(string path, string sql)
    {
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Default);
            new QueryEngine(db).ExecuteNonQuery(sql);
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { return e.Message; }
    }

    private static string? DaoRename(string path) => Dao(path, field => field.Name = "Szxnew");

    private static string? DaoRequiredFalse(string path) => Dao(path, field => field.Required = false);

    // A DAO change to Szxcol, returning DAO's error.
    private static string? Dao(string path, Action<dynamic> change)
    {
        dynamic engine = AceTestDatabase.CreateDaoEngine()!;
        dynamic db = engine.OpenDatabase(path);
        try
        {
            change(db.TableDefs["T"].Fields["Szxcol"]);
            return null;
        }
        catch (System.Runtime.InteropServices.COMException e) { return e.Message; }
        finally
        {
            db.Close();
            AceTestDatabase.ReleaseAbandonedComObjects();
        }
    }

    private const string Select = "SELECT K, Szxcol, Szxcal, Sszx, [カナ], [Tsp ] FROM T ORDER BY K";

    private static string AceRows(string path)
    {
        try
        {
            using OleDbConnection connection = AceTestDatabase.Open(path);
            using OleDbCommand command = connection.CreateCommand();
            command.CommandText = Select;
            using OleDbDataReader reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
                rows.Add(string.Join(":", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i)))));
            return string.Join(", ", rows);
        }
        catch (OleDbException) { return "refused"; }
        finally { OleDbConnection.ReleaseObjectPool(); }
    }

    private static string LibRedRows(string path)
    {
        try
        {
            using var db = JetDatabase.Open(path, JetOpenMode.Read);
            return string.Join(", ", new QueryEngine(db).ExecuteQuery(Select).Rows
                .Select(r => string.Join(":", r.Select(v => v is null ? "NULL" : Convert.ToString(v)))));
        }
        catch (InvalidDataException) { return "refused"; }
    }

    // Every property of T, owner and value, in the order the blob holds them.
    private static string Owners(string path)
    {
        using var db = JetDatabase.Open(path, JetOpenMode.Read);
        var objects = db.OpenTable("MSysObjects");
        var od = objects.Definition;
        object?[] row = objects.Rows().Single(r => (string)r[od.FindColumn("Name")!.Index]! == "T");
        return row[od.FindColumn("LvProp")!.Index] is byte[] { Length: > 0 } lv
            ? string.Join("; ", PropertyBlob.Read(lv).Select(p => $"[{p.Owner}].{p.Name}={p.Value} f{p.Flags:X2}"))
            : "";
    }
}
