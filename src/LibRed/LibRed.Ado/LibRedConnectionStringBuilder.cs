using System.Data.Common;

namespace LibRed.Data;

/// <summary>
/// Connection string builder for the LibRed provider. LibRed connection strings are always
/// <c>Data Source=...</c> pairs, optionally with a database password and a Mode, so unlike EFCore.Jet's
/// <c>DbConnectionStringBuilderExtensions.GetDataSource/SetDataSource</c> (which branch on
/// <c>DataAccessProviderType</c>/ODBC/OLE DB and throw for any other builder type), this reads
/// and writes the "Data Source" key directly - no provider-type gate to fall into.
/// </summary>
// CA1010 asks for ICollection<T>; the non-generic ICollection comes from DbConnectionStringBuilder, which
// every ADO.NET provider inherits as-is.
#pragma warning disable CA1010
public class LibRedConnectionStringBuilder : DbConnectionStringBuilder
#pragma warning restore CA1010
{
    /// <summary>
    /// Reads "Data Source", "DataSource", or "DBQ" (whichever is present - matches
    /// <see cref="LibRedConnection" />'s own tolerant key parsing), but always writes the
    /// canonical "Data Source" key.
    /// </summary>
    public string? DataSource
    {
        get => TryGetValue("Data Source", out var value)
            || TryGetValue("DataSource", out value)
            || TryGetValue("DBQ", out value)
                ? (string)value
                : null;
        set => this["Data Source"] = value;
    }

    /// <summary>
    /// The database password. Reads "Password" (LibRed's own key), "Jet OLEDB:Database Password" (ACE OLE DB's
    /// key) or "PWD" (the ODBC Access driver's key), whichever is present in that order, but always writes the
    /// canonical "Password".
    /// </summary>
    public string? Password
    {
        get => TryGetValue("Password", out var value)
            || TryGetValue("Jet OLEDB:Database Password", out value)
            || TryGetValue("PWD", out value)
                ? (string)value
                : null;
        set => this["Password"] = value;
    }

    /// <summary>
    /// How "Mode", ACE OLE DB's key, opens the file, or null where the string gives none. It is one or more names or
    /// numbers joined by "|", and takes what ACE takes: Read; ReadWrite, Share Deny None or both; Share Deny Write or
    /// Read with Share Exclusive, which read and keep writers out; and Share Exclusive, which keeps everyone out. Any
    /// other combination is refused, and so is a word or number that is no mode.
    /// </summary>
    internal JetOpenMode? Mode
    {
        get
        {
            if (!TryGetValue("Mode", out var value)) return null;
            var text = (string)value;
            int mode = 0;
            foreach (string part in text.Split('|'))
            {
                if (part.Length == 0) break; // what follows an empty part is not read; a blank one is passed over
                if (string.IsNullOrWhiteSpace(part)) continue;
                mode |= ModeFlags(part.Trim()) ?? throw new ArgumentException(
                    $"Format of the initialization string does not conform to the OLE DB specification: Mode={text}.");
            }
            return mode switch
            {
                0 => null,
                1 => JetOpenMode.Read,
                3 or 16 or 19 => JetOpenMode.ReadWrite,
                8 or 13 => JetOpenMode.ShareDenyWrite,
                12 => JetOpenMode.ShareExclusive,
                _ => throw new NotSupportedException($"A database cannot be opened with Mode={text}."),
            };
        }
    }

    /// <summary>The OLE DB DB_MODE flags one part of a Mode names: a name in any case, or a number from 1 to 31 as C
    /// writes one - decimal, hexadecimal after 0x, octal after a 0. Null when it is neither.</summary>
    private static int? ModeFlags(string part)
    {
        switch (part.ToUpperInvariant())
        {
            case "READ": return 1;
            case "WRITE": return 2;
            case "READWRITE": return 3;
            case "SHARE DENY READ": return 4;
            case "SHARE DENY WRITE": return 8;
            case "SHARE EXCLUSIVE": return 12;
            case "SHARE DENY NONE": return 16;
        }

        string digits = part[0] == '+' ? part[1..] : part;
        if (digits.Length == 0 || !char.IsAsciiDigit(digits[0])) return null;
        int radix = digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 : digits[0] == '0' ? 8 : 10;
        try { return Convert.ToInt32(digits, radix) is >= 1 and <= 31 and var flags ? flags : null; }
        catch (Exception e) when (e is FormatException or OverflowException) { return null; }
    }

    /// <summary>
    /// The one connection-string parse every LibRed caller uses: an empty string gives an empty builder, a bare
    /// path (no '=') is taken as the data source, anything else goes through the framework parser (so quoted
    /// values and the Data Source / DataSource / DBQ and password aliases all work). It returns the normalized
    /// form: the canonical "Data Source" (expanded to a full path) and "Password" keys, with the alias spellings
    /// removed. Where aliases are mixed, the value the <see cref="DataSource" /> and <see cref="Password" />
    /// getters would have returned is the one kept.
    /// </summary>
    public static LibRedConnectionStringBuilder Parse(string connectionString)
    {
        var builder = new LibRedConnectionStringBuilder();
        if (string.IsNullOrWhiteSpace(connectionString)) return builder;

        // Allow a bare path as the whole connection string.
        if (!connectionString.Contains('='))
            builder.DataSource = connectionString.Trim();
        else
            // Let the framework parser handle quoted/escaped values. In particular, splitting on
            // semicolons selects the wrong file for a valid value such as Data Source="a;b.accdb".
            // When aliases are mixed, prefer the canonical spelling, then DataSource, then DBQ.
            builder.ConnectionString = connectionString;

        // Leave the data source expanded under its one canonical key, so every caller reads the full path.
        string? dataSource = builder.DataSource;
        if (!string.IsNullOrEmpty(dataSource))
        {
            builder.Remove("DataSource");
            builder.Remove("DBQ");
            builder.DataSource = ExpandPath(dataSource);
        }

        string? password = builder.Password;
        if (password != null)
        {
            builder.Remove("Jet OLEDB:Database Password");
            builder.Remove("PWD");
            builder.Password = password;
        }
        return builder;
    }

    /// <summary>
    /// Resolves to a full path and defaults to a ".accdb" extension - matches EFCore.Jet.Data's
    /// internal <c>JetStoreDatabaseHandling.ExpandFileName</c>/<c>EnsureFileExtension</c>, so
    /// LibRedConnection agrees with <c>JetConnection</c>'s bootstrap (see
    /// <c>LibRedConnection.CreateDatabase</c>) about which file e.g. <c>Data Source=Foo</c> actually names.
    /// Without this, a bare name like "Foo" would resolve here to a different path than the
    /// "Foo.accdb" that DAO/ADOX actually creates, and DatabaseExists/DropDatabase/Open would all
    /// silently look in the wrong place.
    /// </summary>
    private static string ExpandPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return string.IsNullOrEmpty(Path.GetExtension(fullPath)) ? fullPath + ".accdb" : fullPath;
    }
}