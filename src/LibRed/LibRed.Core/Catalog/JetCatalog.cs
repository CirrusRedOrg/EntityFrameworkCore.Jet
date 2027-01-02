using LibRed.Formats;
using LibRed.IO;
using LibRed.Pages;
using LibRed.Storage;
using System.Collections.Concurrent;
using System.Globalization;

namespace LibRed.Catalog;

/// <summary>
/// Reads the system catalog (<c>MSysObjects</c>) to enumerate the tables in a database.
/// </summary>
/// <remarks>
/// Bootstrap: MSysObjects' own TDEF is the page page 0's catalog root pointer names
/// (<see cref="Formats.JetFormatBase.CatalogRootPointerOffset"/>), so we build a <see cref="TableDefinition"/> for it
/// from that page and read its rows like any other table. For a table object, the row's <c>Id</c> is its TDEF
/// page number.
/// </remarks>
public sealed class JetCatalog
{
    // The catalog column bits, and the attachment value bit, as ColumnSpec takes them (raw bytes).
    private const byte Sys = (byte)ColumnFlags.SystemCatalog;
    private const byte SysSid = (byte)(ColumnFlags.SystemCatalog | ColumnFlags.SecurityId);
    private const byte AttachmentValue = (byte)ColumnExtendedFlags.AttachmentValue;

    // MSysObjects — the system catalog. Declared in the real physical (alphabetical) descriptor order with
    // explicit canonical ColumnIds and system flags, exactly as an Access-created file stores it.
    private static readonly ColumnSpec[] MSysObjectsColumns =
    [
        new("Connect", JetDataType.Memo, 0, false, ColumnId: 9, SystemFlags: Sys),
        new("Database", JetDataType.Memo, 0, false, ColumnId: 8, SystemFlags: Sys),
        new("DateCreate", JetDataType.DateTime, 8, true, ColumnId: 4, SystemFlags: Sys),
        new("DateUpdate", JetDataType.DateTime, 8, true, ColumnId: 5, SystemFlags: Sys),
        new("Flags", JetDataType.Int32, 4, true, ColumnId: 7, SystemFlags: Sys),
        new("ForeignName", JetDataType.Text, 510, false, ColumnId: 10, SystemFlags: Sys),
        new("Id", JetDataType.Int32, 4, true, ColumnId: 0, SystemFlags: Sys),
        new("Lv", JetDataType.Ole, 0, false, ColumnId: 13, SystemFlags: Sys),
        new("LvExtra", JetDataType.Ole, 0, false, ColumnId: 16, SystemFlags: Sys),
        new("LvModule", JetDataType.Ole, 0, false, ColumnId: 15, SystemFlags: Sys),
        new("LvProp", JetDataType.Ole, 0, false, ColumnId: 14, SystemFlags: Sys),
        new("Name", JetDataType.Text, 510, false, ColumnId: 2, SystemFlags: Sys),
        new("Owner", JetDataType.Binary, 510, false, ColumnId: 6, SystemFlags: SysSid),
        new("ParentId", JetDataType.Int32, 4, true, ColumnId: 1, SystemFlags: Sys),
        new("RmtInfoLong", JetDataType.Ole, 0, false, ColumnId: 12, SystemFlags: Sys),
        new("RmtInfoShort", JetDataType.Binary, 510, false, ColumnId: 11, SystemFlags: Sys),
        new("Type", JetDataType.Int16, 2, true, ColumnId: 3, SystemFlags: Sys),
    ];

    // MSysACEs — per-object access-control rows. Real physical order + ColumnIds (ObjectId at fixed offset 0).
    private static readonly ColumnSpec[] MSysAcesColumns =
    [
        new("ACM", JetDataType.Int32, 4, true, ColumnId: 2, SystemFlags: Sys),
        new("FInheritable", JetDataType.Boolean, 1, true, ColumnId: 3, SystemFlags: Sys),
        new("ObjectId", JetDataType.Int32, 4, true, ColumnId: 0, SystemFlags: Sys),
        new("SID", JetDataType.Binary, 510, false, ColumnId: 1, SystemFlags: SysSid),
    ];

    // MSysQueries — stored query/view definitions (empty in a fresh database).
    private static readonly ColumnSpec[] MSysQueriesColumns =
    [
        new("Attribute", JetDataType.Byte, 1, true, ColumnId: 1, SystemFlags: Sys),
        new("Expression", JetDataType.Memo, 0, false, ColumnId: 5, SystemFlags: Sys),
        new("Flag", JetDataType.Int16, 2, true, ColumnId: 6, SystemFlags: Sys),
        new("LvExtra", JetDataType.Int32, 4, true, ColumnId: 7, SystemFlags: Sys),
        new("Name1", JetDataType.Text, 510, false, ColumnId: 3, SystemFlags: Sys),
        new("Name2", JetDataType.Text, 510, false, ColumnId: 4, SystemFlags: Sys),
        new("ObjectId", JetDataType.Int32, 4, true, ColumnId: 0, SystemFlags: Sys),
        new("Order", JetDataType.Binary, 510, false, ColumnId: 2, SystemFlags: Sys),
    ];

    // MSysRelationships — relationship (foreign key) definitions (empty in a fresh database).
    private static readonly ColumnSpec[] MSysRelationshipsColumns =
    [
        new("ccolumn", JetDataType.Int32, 4, true, ColumnId: 2, SystemFlags: Sys),
        new("grbit", JetDataType.Int32, 4, true, ColumnId: 1, SystemFlags: Sys),
        new("icolumn", JetDataType.Int32, 4, true, ColumnId: 3, SystemFlags: Sys),
        new("szColumn", JetDataType.Text, 510, false, ColumnId: 5, SystemFlags: Sys),
        new("szObject", JetDataType.Text, 510, false, ColumnId: 4, SystemFlags: Sys),
        new("szReferencedColumn", JetDataType.Text, 510, false, ColumnId: 7, SystemFlags: Sys),
        new("szReferencedObject", JetDataType.Text, 510, false, ColumnId: 6, SystemFlags: Sys),
        new("szRelationship", JetDataType.Text, 510, false, ColumnId: 0, SystemFlags: Sys),
    ];


    // ---- Complex-column system tables (ACE 12 / Access 2007 and later) --------------------------------------
    //
    // Complex columns are Access's multi-value and attachment columns. Their registry is MSysComplexColumns,
    // and each supported element type gets a flat storage table. Jet 4 (.mdb) has none of this — the feature
    // arrived with ACE 12 — so these are only created from version byte 0x02 up.
    //
    // MSysComplexColumns is not optional even for a database that never uses a complex column: ACE consults it
    // on every CREATE TABLE, and without it DDL through the OLE DB provider fails with "Cannot find table or
    // constraint" (isolated in AceDdlOnLibRedDatabaseProbeTest by dropping exactly this table from a working
    // DAO-created database). ACE never writes to it — it only has to resolve.
    //
    // Column ids are the ones the real engine assigns (creation order, which is not the alphabetical order the
    // descriptors are stored in), so a byte-comparison against a DAO-created file lines up.

    private static readonly ColumnSpec[] MSysComplexColumnsColumns =
    [
        new("ColumnName", JetDataType.Text, 510, false, ColumnId: 0, SystemFlags: Sys),
        new("ComplexID", JetDataType.Int32, 4, true, IsAutoNumber: true, ColumnId: 4, SystemFlags: Sys),
        new("ComplexTypeObjectID", JetDataType.Int32, 4, true, ColumnId: 1, SystemFlags: Sys),
        new("ConceptualTableID", JetDataType.Int32, 4, true, ColumnId: 3, SystemFlags: Sys),
        new("FlatTableID", JetDataType.Int32, 4, true, ColumnId: 2, SystemFlags: Sys),
    ];

    /// <summary>The flat storage tables, in the order the engine creates them. Each holds a single
    /// <c>Value</c> column of its element type; Attachment is the exception, carrying the file metadata.
    /// Engine tables, but not part of the catalog, so their columns carry no catalog flag. <c>Key</c> is the value
    /// column a complex column's <c>IdxFKPrimaryScalar</c> keys beside the owner link.</summary>
    internal static readonly (string Name, ColumnSpec[] Columns, string Key)[] MSysComplexTypeTables =
    [
        ("MSysComplexType_UnsignedByte", [new("Value", JetDataType.Byte, 1, true, ColumnId: 0, Ordinal: 0)], "Value"),
        ("MSysComplexType_Short", [new("Value", JetDataType.Int16, 2, true, ColumnId: 0, Ordinal: 0)], "Value"),
        ("MSysComplexType_Long", [new("Value", JetDataType.Int32, 4, true, ColumnId: 0, Ordinal: 0)], "Value"),
        ("MSysComplexType_IEEESingle", [new("Value", JetDataType.Single, 4, true, ColumnId: 0, Ordinal: 0)], "Value"),
        ("MSysComplexType_IEEEDouble", [new("Value", JetDataType.Double, 8, true, ColumnId: 0, Ordinal: 0)], "Value"),
        ("MSysComplexType_GUID", [new("Value", JetDataType.Guid, 16, true, ColumnId: 0, Ordinal: 0)], "Value"),
        ("MSysComplexType_Decimal", [new("Value", JetDataType.FixedPoint, 9, false, ColumnId: 0, Ordinal: 0)], "Value"),
        ("MSysComplexType_Text", [new("Value", JetDataType.Text, 510, false, ColumnId: 0, Ordinal: 0)], "Value"),
        (AttachmentTemplate,
        [
            new("FileData", JetDataType.Ole, 0, false, ColumnId: 3, Ordinal: 0, ExtendedFlags: AttachmentValue),
            new("FileFlags", JetDataType.Int32, 4, true, ColumnId: 5, Ordinal: 0, ExtendedFlags: AttachmentValue),
            new("FileName", JetDataType.Text, 510, false, ColumnId: 1, Ordinal: 0, ExtendedFlags: AttachmentValue),
            new("FileTimeStamp", JetDataType.DateTime, 8, true, ColumnId: 4, Ordinal: 0, ExtendedFlags: AttachmentValue),
            new("FileType", JetDataType.Text, 510, false, ColumnId: 2, Ordinal: 0, ExtendedFlags: AttachmentValue),
            new("FileURL", JetDataType.Memo, 0, false, ColumnId: 0, Ordinal: 0, ExtendedFlags: AttachmentValue),
        ], "FileName"),
    ];

    /// <summary>The attachment column's template.</summary>
    internal const string AttachmentTemplate = "MSysComplexType_Attachment";

    /// <summary>Builds the initial catalog definitions and usage maps in their stored page order.</summary>
    internal static (List<byte[]?> Pages, int GlobalMapPage, int ObjectsPage, int AcesPage, int QueriesPage, int RelationshipsPage)
        BuildBootstrap(JetFormatBase format, Collation sortOrder)
    {
        var pages = new List<byte[]?> { null };
        int Place() { pages.Add(null); return pages.Count - 1; }

        int globalMapPage = Place();
        ColumnSpec[][] systemTables = [MSysObjectsColumns, MSysAcesColumns, MSysQueriesColumns, MSysRelationshipsColumns];
        // Every TDEF first, then every usage map, as ACE lays them out.
        var tdefPages = new int[systemTables.Length];
        for (int table = 0; table < systemTables.Length; table++)
            tdefPages[table] = Place();

        // The system tables take the database collation too: Access writes v1 descriptors on MSys* in a
        // General (v1) database, so anything else would be a mixed-collation file it never produces.
        for (int table = 0; table < systemTables.Length; table++)
        {
            int usageMapPage = Place();
            var (tdef, usageMap) = BuildSystemTable(format, systemTables[table], usageMapPage, sortOrder);
            pages[tdefPages[table]] = tdef;
            pages[usageMapPage] = usageMap;
        }
        pages[globalMapPage] = UsageMap.BuildGlobalMapPage(format, pages.Count);
        int objPage = tdefPages[0], acesPage = tdefPages[1], queriesPage = tdefPages[2], relPage = tdefPages[3];
        return (pages, globalMapPage, objPage, acesPage, queriesPage, relPage);
    }

    /// <summary>Registers and indexes the initial system catalog through the normal database writers.</summary>
    internal static void InitializeBootstrap(JetDatabase db, byte[] sidUsers, byte[] sidAdmin, byte[] sidEngine, byte[] sidCreator)
    {
        int objPage = db.DefinitionPage.CatalogRootPage;
        int acesPage = db.DefinitionPage.AcesRootPage;
        int queriesPage = db.DefinitionPage.QueriesRootPage;
        int relPage = db.DefinitionPage.RelationshipsRootPage;
        // The DAO catalog hierarchy Access navigates: a root (0x0F000000) parents the three containers
        // (Tables/Databases/Relationships); tables live under Tables, MSysDb under Databases. Access looks
        // objects up by (ParentId, Name), so these parents must be exact.
        Table msysObjects = db.OpenTableAt(objPage, "MSysObjects");
        TableDefinition aces = db.OpenTableAt(acesPage, "MSysACEs").Definition;
        void ObjectRow(int id, string name, ObjectType type, ObjectAttributes flags, int parentId, byte[]? owner) =>
            JetCatalog.InsertObjectRow(db.Channel, msysObjects.Definition, name, id, type, parentId,
                unchecked((int)flags), owner, properties: null);
        void Ace(int objectId, byte[] sid, int acm, bool inherit = false) =>
            JetCatalog.InsertAceRow(db.Channel, aces, objectId, sid, acm, inherit);

        // Catalog rows in the real stored order: DAO containers + MSysDb first, then the system tables, then
        // DAO's "SingleRecord" check object. Access's catalog bootstrap walks MSysObjects in this order.
        ObjectRow(JetCatalog.ObjectContainerParentId, "Tables", ObjectType.Container,
            ObjectAttributes.System, parentId: JetCatalog.ContainerParentId, owner: sidEngine);
        ObjectRow(JetCatalog.DatabaseContainerParentId, "Databases", ObjectType.Container,
            ObjectAttributes.System, parentId: JetCatalog.ContainerParentId, owner: sidEngine);
        ObjectRow(JetCatalog.RelationshipContainerParentId, "Relationships", ObjectType.Container,
            ObjectAttributes.System, parentId: JetCatalog.ContainerParentId, owner: sidEngine);
        ObjectRow(JetCatalog.DatabaseObjectId, "MSysDb", ObjectType.Database,
            ObjectAttributes.System, parentId: JetCatalog.DatabaseContainerParentId, owner: sidAdmin);
        ObjectRow(objPage, "MSysObjects", ObjectType.Table,
            ObjectAttributes.System, parentId: JetCatalog.ObjectContainerParentId, owner: sidEngine);
        ObjectRow(acesPage, "MSysACEs", ObjectType.Table,
            ObjectAttributes.System, parentId: JetCatalog.ObjectContainerParentId, owner: sidEngine);
        ObjectRow(queriesPage, "MSysQueries", ObjectType.Table,
            ObjectAttributes.System, parentId: JetCatalog.ObjectContainerParentId, owner: sidEngine);
        ObjectRow(relPage, "MSysRelationships", ObjectType.Table,
            ObjectAttributes.System, parentId: JetCatalog.ObjectContainerParentId, owner: sidEngine);
        ObjectRow(JetCatalog.FirstPagelessObjectId, "SingleRecord", ObjectType.CheckConstraint,
            ObjectAttributes.QueryDef, parentId: JetCatalog.RelationshipContainerParentId, owner: null);

        // Access-control rows (verified per-object-class masks) in the same object order as the catalog rows.
        Ace(JetCatalog.ObjectContainerParentId, sidCreator, 0x0F00FE, inherit: true);
        Ace(JetCatalog.ObjectContainerParentId, sidAdmin, 0x060001);
        Ace(JetCatalog.ObjectContainerParentId, sidUsers, 0x0FFEFF, inherit: true);
        Ace(JetCatalog.DatabaseContainerParentId, sidAdmin, 0x060000);
        Ace(JetCatalog.RelationshipContainerParentId, sidCreator, 0x0F00FE, inherit: true);
        Ace(JetCatalog.RelationshipContainerParentId, sidAdmin, 0x060001);
        Ace(JetCatalog.RelationshipContainerParentId, sidUsers, 0x0FFFFF, inherit: true);
        Ace(JetCatalog.DatabaseObjectId, sidAdmin, 0x06000E); Ace(JetCatalog.DatabaseObjectId, sidUsers, 0x00000E);   // MSysDb
        Ace(objPage, sidAdmin, 0x060000); Ace(objPage, sidUsers, 0x000014);   // MSysObjects
        Ace(acesPage, sidAdmin, 0x060000);                                          // MSysACEs (admin only)
        Ace(queriesPage, sidAdmin, 0x060000); Ace(queriesPage, sidUsers, 0x000014); // MSysQueries
        Ace(relPage, sidAdmin, 0x0E0000); Ace(relPage, sidUsers, 0x000014);   // MSysRelationships

        // The system tables carry the indexes Access uses to navigate the catalog. ParentIdName is the first
        // real index, Id (the PK) second — matching real files.
        // Its first index must use the known definition: catalog name lookup needs this index populated.
        new SchemaEditor(msysObjects.Channel, db.Catalog, db.Collation).AddIndex(
            msysObjects.Definition, "ParentIdName", [("ParentId", false), ("Name", false)],
            isUnique: true, isPrimary: false, disallowNull: false, ignoreNulls: false);
        db.CreateIndex("MSysObjects", "Id", [("Id", false)], isUnique: true, isPrimary: true);
        db.CreateIndex("MSysACEs", "ObjectId", [("ObjectId", false)], disallowNull: true);
        db.CreateIndex("MSysQueries", "ObjectIdAttribute", [("ObjectId", false), ("Attribute", false), ("Order", false)], isUnique: true, isPrimary: true);
        db.CreateIndex("MSysRelationships", "szRelationship", [("szRelationship", false)]);
        db.CreateIndex("MSysRelationships", "szObject", [("szObject", false)]);
        db.CreateIndex("MSysRelationships", "szReferencedObject", [("szReferencedObject", false)]);

        // Complex-column system tables — ACE 12 and later only (see CreateComplexSystemTables).
        if (db.Format.IsAccdb) CreateComplexSystemTables(db, sidEngine);

        // Note: MSysAccessStorage and the MSysNavPane* tables are deliberately NOT created here. Verified across
        // ~135 pure-DAO reference files: none of them carry those tables — Access creates them (plus the nav-pane
        // long SID) itself on first open. Emitting them ourselves both diverged from real DAO output and produced
        // a table Access's compact rejected ("-1206 Unrecognized database format"). A faithful native file mirrors
        // DAO: core catalog only, and Access augments on first open.
    }

    /// <summary>
    /// Creates <c>MSysComplexColumns</c> and the <c>MSysComplexType_*</c> storage tables — the complex-column
    /// (multi-value / attachment) infrastructure Access 2007 / ACE 12 introduced. <b>Jet 4 has none of it</b>,
    /// so the caller gates this on version byte <c>0x02</c> or later.
    ///
    /// <para>The registry table is required even in a database that never uses a complex column: ACE consults
    /// it on every <c>CREATE TABLE</c>, and a database without it rejects DDL through the OLE DB provider with
    /// "Cannot find table or constraint". It stays empty — ACE reads it, never writes it (both facts isolated
    /// in <c>AceDdlOnLibRedDatabaseProbeTest</c>). The storage tables are created for completeness so a
    /// complex column added later has somewhere to live.</para>
    ///
    /// <para>These go through the ordinary writers, so each gets its TDEF, usage map, catalog row and index
    /// roots the same way a user table does; the rows are then corrected to the system flags and owner the
    /// real engine writes. Page numbers therefore follow LibRed's own allocation rather than matching a
    /// DAO-created file position for position — DAO's numbering is a consequence of how it lays out the core
    /// four tables' usage maps and index roots, which LibRed does differently.</para>
    /// </summary>
    private static void CreateComplexSystemTables(JetDatabase db, byte[] sidEngine)
    {
        db.CreateTable("MSysComplexColumns", MSysComplexColumnsColumns);
        // Index names, order and flags as the engine writes them: the ComplexID primary key first, then the
        // two non-unique lookups the engine uses to find a table's complex columns.
        db.CreateIndex("MSysComplexColumns", "IdxID", [("ComplexID", false)],
            isUnique: true, isPrimary: true, disallowNull: true, ignoreNulls: true);
        db.CreateIndex("MSysComplexColumns", "IdxConceptualTableID", [("ConceptualTableID", false)],
            disallowNull: true, ignoreNulls: true);
        db.CreateIndex("MSysComplexColumns", "IdxFlatTableID", [("FlatTableID", false)],
            disallowNull: true, ignoreNulls: true);
        // The registry carries the plain system flag, the flat storage tables ComplexStorage as well — as the real
        // engine writes them.
        MarkAsSystemTable(db, "MSysComplexColumns", ObjectAttributes.System, sidEngine);

        foreach ((string name, ColumnSpec[] columns, _) in MSysComplexTypeTables)
        {
            db.CreateTable(name, columns);
            MarkAsSystemTable(db, name, ObjectAttributes.System | ObjectAttributes.ComplexStorage, sidEngine);
        }
    }

    /// <summary>Corrects the MSysObjects row the ordinary writers gave a system table to what the engine writes:
    /// the system flags and the engine's owner.</summary>
    private static void MarkAsSystemTable(JetDatabase db, string name, ObjectAttributes flags, byte[] sidEngine)
    {
        TableDefinition definition = db.Catalog.FindTable(name)
            ?? throw new InvalidOperationException($"'{name}' was not found after creating it.");

        new SchemaEditor(db.Channel, db.Catalog, db.Collation).UpdateCatalogRows("MSysObjects", "Id",
            definition.DefinitionPage, required: true, ("Flags", unchecked((int)flags)), ("Owner", sidEngine));
        db.Catalog.Invalidate();
    }

    /// <summary>Builds a system table's TDEF page and its owned/free usage-map page. Long-value (Memo/Ole)
    /// columns each get an owned+free map on that page (rows 2 onward, after the two data-page maps), so a
    /// row that stores a long value — e.g. an <c>MSysObjects</c> catalog row carrying an <c>LvProp</c> blob —
    /// has somewhere to record its LVAL page.</summary>
    private static (byte[] Tdef, byte[] UsageMap) BuildSystemTable(
        JetFormatBase format, IReadOnlyList<ColumnSpec> columns, int usageMapPage, Collation collation)
    {
        var longValueCols = columns.Select((c, pos) => (c, id: c.ColumnId ?? pos))
            .Where(x => x.c.Type is JetDataType.Memo or JetDataType.Ole).ToList();
        var longValueSpecs = new List<LongValueColumnSpec>(longValueCols.Count);
        for (int j = 0; j < longValueCols.Count; j++)
            longValueSpecs.Add(new LongValueColumnSpec(longValueCols[j].id, UsedRow: 2 + 2 * j, FreeRow: 3 + 2 * j, MapPage: usageMapPage));

        byte[] tdef = TableDefinition.Build(format, TableType.System, columns, collation,
            longValueColumns: longValueSpecs, usageMapPage: usageMapPage).Page;
        var tdefPage = new byte[format.PageSize];
        Array.Copy(tdef, tdefPage, format.PageSize);   // these system TDEFs fit one page

        byte[] usageMap = UsageMap.NewMapPage(format, 2 + longValueCols.Count * 2);
        return (tdefPage, usageMap);
    }

    /// <summary>The <c>MSysObjects.ParentId</c> of a top-level user object — the database's object container,
    /// a constant <c>0x0F000001</c>. Used for both table and query/view objects (verified vs Northwind).</summary>
    internal const int ObjectContainerParentId = 0x0F000001;

    /// <summary>The <c>MSysObjects.ParentId</c> of a relationship object — the Relationships container,
    /// <c>0x0F000003</c> (verified vs ACE). A relationship may share its name with a table or a query but not with
    /// another relationship (verified vs ACE).</summary>
    internal const int RelationshipContainerParentId = 0x0F000003;

    /// <summary>The <c>MSysObjects.ParentId</c> of <c>MSysDb</c> — the Databases container, <c>0x0F000002</c>.</summary>
    internal const int DatabaseContainerParentId = 0x0F000002;

    /// <summary>The <c>MSysObjects.ParentId</c> of every container — <c>Tables</c>, <c>Forms</c>, <c>Reports</c> and the
    /// rest, each a row of its own whose <c>Id</c> its objects carry as their <c>ParentId</c>. <c>0x0F000000</c> itself
    /// has no row (system-catalog §11).</summary>
    internal const int ContainerParentId = 0x0F000000;

    /// <summary>The <c>MSysObjects.Id</c> of the database object, <c>MSysDb</c>.</summary>
    internal const int DatabaseObjectId = 0x10000000;

    /// <summary>The first <c>MSysObjects.Id</c> of an object with no TDEF page to take its id from — a query, a
    /// relationship, the <c>SingleRecord</c> pseudo-object. They count up from here, so they are negative.</summary>
    internal const int FirstPagelessObjectId = unchecked((int)0x80000000);


    // MSysObjects TDEF page — the catalog root, from the page-0 bootstrap pointer.
    private readonly int _catalogPage;

    private readonly PageChannel _channel;

    /// <param name="channel">The database's pages.</param>
    /// <param name="page0">Its decoded page 0, when the caller already has it; read from <paramref name="channel"/>
    /// otherwise.</param>
    internal JetCatalog(PageChannel channel, DatabaseDefinitionPage? page0 = null)
    {
        if (page0 is null)
        {
            page0 = new DatabaseDefinitionPage();
            page0.Read(channel.ReadPage(0), channel.Format);
        }
        _catalogPage = page0.CatalogRootPage;
        _channel = channel;
        Names = NamesIn(page0.Collation);
        _tableDefinitions = new(Names);
        _relationships = new(Names);
    }

    /// <summary>How ACE tells two object names apart: as text in the database's collation, so a name matches one
    /// that differs from it only in case, width, kana type, a ligature (<c>ss</c> and <c>ß</c>), a character the
    /// collation gives no weight or trailing spaces, and not one the collation tells apart, such as <c>µ</c> and
    /// <c>Μ</c>. Measured for table names on lookup and create, and for column names on lookup; a new column is
    /// refused on the same terms, which is stricter than ACE (docs/format/system-catalog.md).</summary>
    public IEqualityComparer<string> Names { get; }

    /// <summary>The <see cref="Names"/> of a database in <paramref name="collation"/>.</summary>
    /// <remarks>A collation LibRed cannot key yet still names its objects: comparing them case-insensitively keeps
    /// such a file readable, where its comparer would refuse the first lookup.</remarks>
    internal static IEqualityComparer<string> NamesIn(Collation collation) =>
        collation.IsIndexKeyEncodable ? JetTextComparer.ForNames(collation) : StringComparer.OrdinalIgnoreCase;

    /// <summary>MSysObjects' own definition, read from the TDEF page page 0's catalog root names — what every
    /// catalog lookup reads it by. Needs no index of its own: the bootstrap reads it before its first index is
    /// written.</summary>
    internal TableDefinition MSysObjects
    {
        get
        {
            EnsureFresh();
            if (_tableDefinitions.TryGetValue("MSysObjects", out DecodedTable? held)
                && !held.ValidateCatalog && held.Definition is { } cached) return cached;
            TableDefinition definition = ReadTableDefinition(_catalogPage, "MSysObjects", isSystem: true,
                out bool reused, held?.Metadata);
            _tableDefinitions["MSysObjects"] = new DecodedTable(definition,
                _channel.ReadPageShared(_catalogPage).Data, default, default, metadata: reused ? held!.Metadata : null);
            return definition;
        }
    }

    /// <summary>A bounded DDL cache. Live table-state snapshots are held weakly, separately from the schema;
    /// row writes refresh those snapshots on demand without discarding the decoded DDL.</summary>
    private readonly Dictionary<string, DecodedTable> _tableDefinitions;
    private long _definitionGeneration;
    private WeakReference<IReadOnlyList<TableDefinition>>? _tables;
    private string[]? _tableNames;
    private CatalogRows? _tableDirectory;
    private long _tablesImageGeneration = -1;

    private sealed class DecodedTable
    {
        internal DecodedTable(TableDefinition definition, ReadOnlyMemory<byte> page,
            ReadOnlyMemory<byte> properties, ObjectAttributes flags, int catalogPage = 0,
            ReadOnlyMemory<byte> catalogImage = default, TableDefinition.DdlMetadata? metadata = null)
        {
            Metadata = metadata ?? new TableDefinition.DdlMetadata(definition);
            definition.Metadata = Metadata;
            Snapshot = new WeakReference<TableDefinition>(definition);
            Page = page;
            Properties = properties;
            Flags = flags;
            CatalogPage = catalogPage;
            CatalogImage = catalogImage;
        }

        internal TableDefinition.DdlMetadata Metadata { get; }
        internal WeakReference<TableDefinition> Snapshot { get; }
        internal TableDefinition? Definition => Snapshot.TryGetTarget(out TableDefinition? definition) ? definition : null;
        internal ReadOnlyMemory<byte> Page { get; }
        internal ReadOnlyMemory<byte> Properties { get; }
        internal ObjectAttributes Flags { get; }
        internal int CatalogPage { get; set; }
        internal ReadOnlyMemory<byte> CatalogImage { get; set; }
        internal bool ValidateCatalog { get; set; }
        public long ImageGeneration { get; set; } = -1;
    }

    private bool EnsureFresh()
    {
        if (_definitionGeneration == _channel.SchemaGeneration) return false;
        Invalidate(publish: false);
        return true;
    }

    /// <summary>All tables in the database (user and system).</summary>
    public IReadOnlyList<TableDefinition> Tables
    {
        get
        {
            TableDefinition mo = MSysObjects;
            long generation = _channel.ImageGeneration;
            if (!_channel.InTransaction && _tablesImageGeneration == generation
                && _tables is not null && _tables.TryGetTarget(out IReadOnlyList<TableDefinition>? cached))
                return cached;
            if (_tableNames is not null && _tableDirectory is not null && _tableDirectory.Matches(_channel, mo))
            {
                IReadOnlyList<TableDefinition> current = Array.AsReadOnly(_tableNames.Select(FindTable)
                    .Where(t => t is not null).Cast<TableDefinition>().ToArray());
                if (!_channel.InTransaction)
                {
                    _tables = new WeakReference<IReadOnlyList<TableDefinition>>(current);
                    _tablesImageGeneration = _channel.ImageGeneration;
                }
                return current;
            }
            var columns = mo.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
            var tables = new List<TableDefinition>();
            var objects = new Table(_channel, mo, this, databaseCollation: null);
            foreach ((RowId id, object?[] row) in objects.Rows(objects.DecodeOnly(
                         [columns["Id"], columns["Name"], columns["Type"]])).WithIds())
                if (row[columns["Type"]] is short t && (ObjectType)t == ObjectType.Table)
                    tables.Add(ReadTable(row, mo, columns, objects, id));
            IReadOnlyList<TableDefinition> result = tables.AsReadOnly();
            _tableNames = tables.Select(t => t.Name).ToArray();
            _tableDirectory = new CatalogRows(_channel, mo);
            // The directory is DDL metadata. Materialised live snapshots may be reused at the same image
            // generation, but never keep those snapshots alive just because the catalog remains open.
            if (!_channel.InTransaction)
            {
                _tables = new WeakReference<IReadOnlyList<TableDefinition>>(result);
                _tablesImageGeneration = _channel.ImageGeneration;
            }
            return result;
        }
    }

    /// <summary>
    /// The account SIDs <b>as this database masks them</b>: the admin user, who owns an object LibRed creates
    /// (LibRed acts as the default workgroup's admin), the Users group, and the Creator placeholder a container's
    /// inheritable grant names in place of whoever creates an object in it. Every on-disk SID is a workgroup
    /// account SID XOR'd with a keystream that differs per file and is stored nowhere, but which page 0 determines
    /// (page-00 §2.3). An object written into a file has to carry that file's SIDs, or its owner decodes to no
    /// account at all.
    /// </summary>
    /// <remarks>From page 0 rather than from <c>MSysObjects</c>' own Engine-owned row, which gives the same mask
    /// away: an Access-encrypted <c>.accdb</c> can leave that row's owner un-re-masked, and only page 0 follows the
    /// key the file has now.</remarks>
    public (byte[] Admin, byte[] Users, byte[] Creator) SecuritySids
    {
        get
        {
            ReadOnlySpan<byte> page0 = _channel.ReadPageShared(0).Span;
            return (Crypto.SidKeystream.MaskAccount(page0, Crypto.SidKeystream.AdminAccount, _channel.Format),
                Crypto.SidKeystream.MaskAccount(page0, Crypto.SidKeystream.UsersAccount, _channel.Format),
                Crypto.SidKeystream.MaskAccount(page0, Crypto.SidKeystream.CreatorAccount, _channel.Format));
        }
    }

    /// <summary>Every stored query in the database, by name, each read by <see cref="FindQuery"/>.</summary>
    public IReadOnlyDictionary<string, StoredQuery> Queries
    {
        get
        {
            Dictionary<string, StoredQuery> queries = [with(Names)];
            TableDefinition mo = MSysObjects;
            var columns = mo.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
            var names = new Dictionary<int, string>();
            TableDefinition? mq = null;
            foreach (object?[] row in new Table(_channel, mo, this, databaseCollation: null).Rows())
            {
                if (row[columns["Type"]] is not short t) continue;
                if ((ObjectType)t == ObjectType.Query)
                    names[(int)row[columns["Id"]]!] = (string)row[columns["Name"]]!;
                else if ((ObjectType)t == ObjectType.Table && string.Equals(row[columns["Name"]] as string, "MSysQueries", StringComparison.OrdinalIgnoreCase))
                    mq = ReadTable(row, mo, columns);
            }
            if (mq is null || names.Count == 0) return queries;
            var queryColumns = mq.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
            foreach (var group in new Table(_channel, mq, this, databaseCollation: null).Rows().Where(r => r[queryColumns["ObjectId"]] is int id && names.ContainsKey(id))
                         .GroupBy(r => (int)r[queryColumns["ObjectId"]]!))
                if (ReadQuery(group.ToList(), queryColumns) is { } query)
                    queries[names[group.Key]] = query;
            return queries;
        }
    }

    /// <summary>Requests schema revalidation, optionally publishing a schema change. Unaffected DDL survives.</summary>
    internal void Invalidate(bool publish = true)
    {
        // Keep the decoded DDL, but require a fresh catalog row before trusting it. A property blob can
        // change on continuation/LVAL pages without replacing the row's own data page.
        foreach (DecodedTable table in _tableDefinitions.Values)
        {
            table.ValidateCatalog = true;
            table.ImageGeneration = -1;
        }
        _tables = null;
        _tableNames = null;
        _tableDirectory = null;
        if (publish) _channel.MarkSchemaChanged();
        _definitionGeneration = _channel.SchemaGeneration;
    }

    /// <summary>Every complex (multi-value / attachment) column in the database, wired to the table its
    /// values live in. Empty when the file has no <c>MSysComplexColumns</c> — a Jet 4 database has none.</summary>
    public IReadOnlyList<ComplexColumn> ComplexColumns
    {
        get { return LoadComplexColumns().AsReadOnly(); }
    }

    /// <summary>The complex column <paramref name="column"/> of <paramref name="table"/>, or null when that
    /// column is not a complex one.</summary>
    public ComplexColumn? FindComplexColumn(string table, string column) =>
        ComplexColumns.FirstOrDefault(c =>
            Names.Equals(c.OwnerTable.Name, table) && Names.Equals(c.ColumnName, column));

    /// <summary>
    /// Reads <c>MSysComplexColumns</c> — every row, or only those of the table whose definition page is
    /// <paramref name="ownerPage"/>, sought through its <c>ConceptualTableID</c> index — and resolves each row to its
    /// owner table, its flat table and the flat table's two bookkeeping columns, each table found by its id. A row
    /// whose tables are missing is skipped rather than throwing: the catalog must stay readable even where the
    /// complex wiring is incomplete.
    /// </summary>
    internal List<ComplexColumn> LoadComplexColumns(int? ownerPage = null)
    {
        var resolved = new List<ComplexColumn>();
        if (FindTable("MSysComplexColumns") is not { } definition) return resolved;
        var definitions = new Dictionary<int, TableDefinition> { [definition.DefinitionPage] = definition };

        if (definition.FindColumn("ColumnName") is not { Index: var name } || definition.FindColumn("ComplexID") is not { Index: var id }
            || definition.FindColumn("ConceptualTableID") is not { Index: var owner }
            || definition.FindColumn("FlatTableID") is not { Index: var flat })
            return resolved;
        int? elementType = definition.FindColumn("ComplexTypeObjectID")?.Index;

        var complexColumns = new Storage.Table(_channel, definition, this, databaseCollation: null);
        IEnumerable<object?[]> rows = ownerPage is not { } page ? complexColumns.Rows()
            : complexColumns.RowsWithKey([owner], [page], r => r[owner] is int o && o == page).Select(r => r.Values);
        foreach (object?[] row in rows)
        {
            if (row[name] is not string columnName) continue;
            if (Resolve(row[owner]) is not { } ownerTable || Resolve(row[flat]) is not { } flatTable) continue;
            // The row holds the column's name as its table stores it (every complex column of every fixture file),
            // so it is matched exactly: a name looked up as typed could match a twin as well.
            if (!ownerTable.Columns.Any(c => string.Equals(c.Name, columnName, StringComparison.Ordinal))) continue;

            // Structural, never by name: the primary index names the per-value id, and the one non-unique
            // single-column index names the link back to the owning record.
            ColumnDef? valueId = flatTable.Indexes.FirstOrDefault(i => i.IsPrimaryKey)?.Columns is [{ Column: { } pk }] ? pk : null;
            ColumnDef? ownerLink = flatTable.Indexes
                .FirstOrDefault(i => !i.IsUnique && !i.IsPrimaryKey && i.Columns.Count == 1)?.Columns[0].Column;
            if (valueId is null || ownerLink is null || valueId == ownerLink) continue;

            resolved.Add(new ComplexColumn(
                columnName, row[id] is null ? 0 : Convert.ToInt32(row[id], CultureInfo.InvariantCulture),
                ownerTable, flatTable, ownerLink, valueId,
                elementType is { } element ? Resolve(row[element])?.Name : null));
        }
        return resolved;

        TableDefinition? Resolve(object? value)
        {
            if (value is null) return null;
            int page = Convert.ToInt32(value, CultureInfo.InvariantCulture);
            if (definitions.TryGetValue(page, out TableDefinition? table)) return table;
            return TableWithId(page) is { } found ? definitions[page] = found : null;
        }
    }

    /// <summary>The table whose MSysObjects id (its TDEF page) is <paramref name="id"/>.</summary>
    internal TableDefinition? TableWithId(object? id)
    {
        if (id is null) return null;
        TableDefinition mo = MSysObjects;
        var columns = mo.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
        int page = Convert.ToInt32(id, CultureInfo.InvariantCulture);
        foreach (var row in new Table(_channel, mo, this, databaseCollation: null).RowsWithKey([columns["Id"]], [page],
                     r => r[columns["Id"]] is int p && p == page && r[columns["Type"]] is short t && (ObjectType)t == ObjectType.Table))
            return ReadTable(row.Values, mo, columns, sourceRow: row.Id);
        return null;
    }

    /// <summary>All relationships (foreign keys) defined in the database.</summary>
    public IReadOnlyList<ForeignKey> Relationships { get { return LoadRelationships(); } }

    /// <summary>Relationships for which <paramref name="table"/> is the referencing (child) table.</summary>
    public IEnumerable<ForeignKey> ForeignKeysOf(string table) => LoadRelationships("szObject", table);

    /// <summary>Relationships for which <paramref name="table"/> is the referenced (parent) table, in the order the
    /// parent's incoming relationship blocks are stored (§3.6), sorted by their <c>.r</c> names — the order ACE applies
    /// a deleted or re-keyed row's relationships in (measured: a relationship dropped and added again keeps its place
    /// there, and ACE its turn; with blocks numbered 2 and 17, <c>.rBB</c> before <c>.rC</c>, the 17 goes first). Each
    /// block names its relationship's block on the child, by number and the child's TDEF page.</summary>
    public IEnumerable<ForeignKey> ReferencesTo(string table)
    {
        IReadOnlyList<ForeignKey> relationships = LoadRelationships("szReferencedObject", table);
        if (relationships.Count < 2 || FindTable(table) is not { } parent) return relationships;
        var incoming = parent.LogicalIndexes.Where(l => l.IsIncomingRelationship).Select(l => l.Block).ToList();
        int Place(ForeignKey relationship) =>
            FindTable(relationship.Table) is { } child
            && OutgoingBlock(child.LogicalIndexes, relationship.Name) is { } outgoing
            && incoming.FindIndex(b => b.IsIncomingFor(outgoing.Block.Number, child.DefinitionPage)) is var at and >= 0
                ? at : int.MaxValue;
        return relationships.OrderBy(Place);
    }

    /// <summary>A relationship's block on its child table.</summary>
    private LogicalIndexDef? OutgoingBlock(IEnumerable<LogicalIndexDef>? blocks, string relationship) =>
        blocks?.FirstOrDefault(l => l.Block.IsOutgoing(relationship, Names));

    /// <summary>The relationships called <paramref name="name"/> — one, unless the catalog is damaged.</summary>
    public IEnumerable<ForeignKey> RelationshipsNamed(string name) => LoadRelationships("szRelationship", name);

    /// <summary>User (non-system) tables only.</summary>
    public IEnumerable<TableDefinition> UserTables => Tables.Where(t => !t.IsSystem);

    /// <summary>Reads MSysObjects whole — its row pages and its indexes' pages — as a Jet user connects, so that the
    /// connection holds the catalog as the file had it then: an object another user creates afterwards is not found
    /// until the connection's poll has seen that user's slot move, as an ACE connection, which reads its catalog as it
    /// connects, does not find it (measured, ACE 16, a connection of the process that had run nothing: a table created
    /// after it connected gave 3078 until its poll).</summary>
    internal void ReadAtConnect()
    {
        TableDefinition mo = MSysObjects;
        foreach (object?[] _ in new Table(_channel, mo, this, databaseCollation: null).Rows(new bool[mo.Columns.Count])) { }
        var maps = new UsageMap(_channel, mo);
        foreach (IndexDef index in mo.RealIndexes)
            if (index.UsageMap.Page != 0)
                foreach (int page in maps.PagesInMap(index.UsageMap.Row, index.UsageMap.Page))
                    _channel.ReadPageShared(page);
    }

    // How many real indexes each table had as a statement of this connection first opened it since the connection's
    // cache was last dropped (PageCache.Drops), by definition page.
    private readonly Dictionary<int, int> _indexesAsOpened = [];
    private long _indexesAsOpenedDrops;

    /// <summary>A statement of a Jet user opens <paramref name="table"/>, as its definition page read under the table
    /// lock has it. A table that has gained a real index since the connection first opened it — another user's
    /// <c>CREATE INDEX</c>, or a relationship that gave the table an index — is refused with ACE's 3159 to every
    /// statement but one that opens it <paramref name="toInsert"/>, until the connection's poll drops its cache or the
    /// connection changes the table's design itself (<see cref="Redesigning"/>).</summary>
    /// <remarks>Measured, ACE 16, two connections: after the other's <c>CREATE INDEX</c>, and its
    /// <c>ADD CONSTRAINT … FOREIGN KEY</c> on the child, every <c>SELECT</c>, <c>UPDATE</c> and <c>DELETE</c> of the
    /// table fails with 3159 and an <c>INSERT</c> goes ahead, writing the new index, until the poll; a table the
    /// connection had not opened, a relationship's parent (no index gained), a table that lost an index or gained a
    /// column are not refused; the connection's own <c>CREATE TABLE</c> changes nothing, and its own
    /// <c>CREATE INDEX</c> on the table ends the refusal.</remarks>
    internal void Opening(TableDefinition table, bool toInsert)
    {
        if (_channel.UserNumber is null) return;
        long drops = _channel.CacheDrops;
        if (drops != _indexesAsOpenedDrops)
        {
            _indexesAsOpened.Clear();
            _indexesAsOpenedDrops = drops;
        }
        int indexes = table.RealIndexes.Count();
        if (_indexesAsOpened.TryAdd(table.DefinitionPage, indexes) || indexes <= _indexesAsOpened[table.DefinitionPage] || toInsert)
            return;
        throw new InvalidOperationException("Not a valid bookmark.");
    }

    /// <summary>This connection is about to change the design of the table whose definition is on
    /// <paramref name="definitionPage"/>: it reads the table anew for that, and its next open is its first
    /// (<see cref="Opening"/>).</summary>
    internal void Redesigning(int definitionPage) => _indexesAsOpened.Remove(definitionPage);

    /// <summary>The table called <paramref name="name"/>, or null when that name is not a table's.</summary>
    public TableDefinition? FindTable(string name) => FindObject(name) as TableDefinition;

    /// <summary>The stored query called <paramref name="name"/>, or null when that name is not a query's.</summary>
    public StoredQuery? FindQuery(string name) => FindObject(name) as StoredQuery;

    /// <summary>
    /// The object called <paramref name="name"/> in the Tables container, found by one seek in <c>MSysObjects</c> and
    /// returned as what its <c>Type</c> makes it: a table's <see cref="TableDefinition"/>, a <see cref="StoredQuery"/>, or null
    /// for any other kind of object, or none. User-table parses are reused only while both the catalog-row page
    /// and TDEF image remain unchanged; changed images take the seek and decode path again.
    /// </summary>
    private object? FindObject(string name)
    {
        // Every schema invalidation advances the pool generation too. A previously validated decode at
        // this generation therefore needs neither another schema check nor another page-cache lookup.
        long generation = _channel.InTransaction ? -1 : _channel.ImageGeneration;
        _tableDefinitions.TryGetValue(name, out DecodedTable? system);
        if (system is not null && generation >= 0 && system.ImageGeneration == generation
            && system.Definition is { } snapshot)
            return snapshot;
        if (EnsureFresh()) _tableDefinitions.TryGetValue(name, out system);
        if (system is { ValidateCatalog: false } && system.Metadata.IsSystem && name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)
            && system.Definition is { } systemDefinition)
        {
            system.ImageGeneration = generation;
            return systemDefinition;
        }
        // An unchanged catalog-row page preserves the name, flags and property descriptor. Managed schema
        // changes (including property/continuation changes) publish the shared generation; an unknown external
        // write must invalidate the entire pool. Data writes also replace the TDEF image, refreshing its counts.
        if (system is { CatalogPage: > 0, ValidateCatalog: false })
        {
            // Transaction-local overlays have their own images, not the committed pool's generation.
            // Always compare those images directly, including after a statement/savepoint rollback.
            if (_channel.ReadPageShared(system.CatalogPage).Data.Equals(system.CatalogImage))
            {
                if (system.Metadata.NextDefinitionPage == 0
                    && _channel.ReadPageShared(system.Metadata.DefinitionPage).Data.Equals(system.Page)
                    && system.Definition is { } definition)
                {
                    system.ImageGeneration = generation;
                    return definition;
                }
                // Its catalog row is unchanged: refresh the definition through the same reader without
                // seeking and decoding that row (and its long property blob) again on every row write.
                return ReadTable(null, MSysObjects, null, known: system);
            }
        }
        TableDefinition mo = MSysObjects;
        var columns = mo.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
        object? found = FindObjectRow(JetCatalog.ObjectContainerParentId, name, mo) is not { } row ? null
            : row.Values[columns["Type"]] switch
            {
                short t when (ObjectType)t == ObjectType.Table => ReadTable(row.Values, mo, columns, sourceRow: row.Id),
                short t when (ObjectType)t == ObjectType.Query => ReadQuery((int)row.Values[columns["Id"]]!),
                _ => null,
            };
        if (found is null) _tableDefinitions.Remove(name);
        return found;
    }

    /// <summary>A table's definition from its <c>MSysObjects</c> row: its TDEF — the row's <c>Id</c> is that page — with
    /// what the row adds, its flags and the column and table properties in its <c>LvProp</c>.</summary>
    private TableDefinition ReadTable(object?[]? row, TableDefinition mo, Dictionary<string, int>? columns,
        Table? source = null, RowId sourceRow = default, DecodedTable? known = null)
    {
        // Without its name or its Id the row names no table. ACE refuses such a table too (measured): a null Id
        // reads as "Unrecognized database format", and a null Name fails the table list.
        string name = known?.Metadata.Name ?? row![columns!["Name"]] as string
            ?? throw new InvalidDataException("A table's MSysObjects row has no Name.");
        int definitionPage = known?.Metadata.DefinitionPage ?? (row![columns!["Id"]] is int id ? id
            : throw new InvalidDataException($"The MSysObjects row of table '{name}' has no Id."));
        EnsureFresh();
        // Enumeration and name lookup decode through this same path. Reuse the kept system definitions
        // here too, rather than repeatedly decoding them just to discard them from a user-table schema view.
        // The bootstrap definition still needs its catalog flags/properties attached below.
        if (!_tableDefinitions.TryGetValue(name, out DecodedTable? held)
            || held.Metadata.DefinitionPage != definitionPage || held.Metadata.Name != name)
            held = null;
        if (held is { ValidateCatalog: false } && definitionPage != _catalogPage && held.Metadata.IsSystem
            && name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)
            && held.Definition is { } systemDefinition) return systemDefinition;

        // Enumeration first reads just the object key/type. Non-tables and already-known fixed system
        // tables never need their other columns (including long property blobs) materialised.
        if (source is not null)
            row = source.GetRow(sourceRow)
                ?? throw new InvalidDataException($"Catalog row {sourceRow.Page}:{sourceRow.Row} disappeared while reading '{name}'.");
        // A null Flags is no flags: ACE reads the table as usual (measured).
        var flags = known?.Flags ?? (row![columns!["Flags"]] is int stored ? (ObjectAttributes)unchecked((uint)stored) : 0);
        ReadOnlyMemory<byte> propertyBlob = known?.Properties ?? (row![columns!["LvProp"]] as byte[]);
        ReadOnlyMemory<byte> page = default;
        if (held is not null)
        {
            page = _channel.ReadPageShared(definitionPage).Data;
            if (held.Metadata.NextDefinitionPage == 0 && page.Equals(held.Page)
                && flags == held.Flags && propertyBlob.Span.SequenceEqual(held.Properties.Span)
                && held.Definition is { } snapshot)
            {
                held.ValidateCatalog = false;
                held.ImageGeneration = _channel.InTransaction ? -1 : _channel.ImageGeneration;
                // The same object may now occupy a different catalog page. Validate its current row's
                // page next time, rather than accepting the old page after its row has been removed.
                held.CatalogPage = known?.CatalogPage ?? sourceRow.Page;
                held.CatalogImage = held.CatalogPage > 0 ? _channel.ReadPageShared(held.CatalogPage).Data : default;
                return snapshot;
            }
        }
        if (page.IsEmpty) page = _channel.ReadPageShared(definitionPage).Data;

        // A table is "system" (excluded from the user-table list, as Access's own schema view
        // does) if it is flagged system or hidden, or is named as engine/temporary infrastructure:
        // MSys*, a leading '~' (temp), or a leading '#' (e.g. EFCore.Jet's hidden #Dual helper).
        bool isSystem = (flags & (ObjectAttributes.System | ObjectAttributes.SystemAttribute | ObjectAttributes.Hidden)) != 0
                        || name.StartsWith("MSys", StringComparison.Ordinal)
                        || name.StartsWith('~')
                        || name.StartsWith('#');

        bool reused = false;
        bool sameProperties = held is not null && flags == held.Flags
            && propertyBlob.Span.SequenceEqual(held.Properties.Span);
        TableDefinition definition = definitionPage == _catalogPage ? mo
            : ReadTableDefinition(definitionPage, name, isSystem, out reused,
                sameProperties ? held!.Metadata : null);
        definition.ObjectFlags = flags;
        // Attach column DefaultValue and table CHECK properties from the extended-properties (LvProp) blob.
        if (!reused && propertyBlob is { Length: > 0 })
        {
            IReadOnlyList<PropertyBlob.Property> properties = PropertyBlob.Read(propertyBlob.Span);
            var defaults = PropertyBlob.ReadColumnDefaults(properties, Names);
            var required = PropertyBlob.ReadColumnsWith(properties, PropertyBlob.RequiredProperty, true, Names);
            var noZeroLength = PropertyBlob.ReadColumnsWith(properties, PropertyBlob.AllowZeroLengthProperty, false, Names);
            foreach (ColumnDef column in definition.Columns)
            {
                if (defaults.TryGetValue(column.Name, out string? value))
                    column.DefaultValue = value;
                if (required.Contains(column.Name))
                    column.IsNullable = false;
                if (noZeroLength.Contains(column.Name))
                    column.AllowZeroLength = false;
                (column.ValidationRule, column.ValidationText) = PropertyBlob.ReadValidation(properties, column.Name);
                // A calculated column's expression and REAL result type live here, not in the descriptor
                // (§3.4a). Without them the stored payload can only be guessed from its width, which is
                // wrong whenever the declared and expression types differ.
                if (column.IsCalculated)
                    (column.CalculatedExpression, column.CalculatedResultType) =
                        PropertyBlob.ReadCalculated(properties, column.Name);
            }

            var checks = PropertyBlob.ReadCheckConstraints(properties);
            if (checks.Count > 0) definition.CheckConstraints = checks;

            (definition.ValidationRule, definition.ValidationText) = PropertyBlob.ReadValidation(properties, "");
        }
        // ACE will not load a table whose calculated column has no Expression property: the database opens, but
        // everything that loads that table fails "Property not found." (measured, fixed or variable column).
        if (definition.Columns.FirstOrDefault(c => c.IsCalculated && c.CalculatedExpression is null) is { } orphan)
            throw new InvalidDataException($"Calculated column '{name}.{orphan.Name}' has no Expression property.");
        if (_tableDefinitions.Count >= 64 && !_tableDefinitions.ContainsKey(name))
            _tableDefinitions.Remove(_tableDefinitions.Keys.First(key =>
                !string.Equals(key, "MSysObjects", StringComparison.OrdinalIgnoreCase)));
        int catalogPage = known?.CatalogPage ?? sourceRow.Page;
        _tableDefinitions[name] = new DecodedTable(definition, page, propertyBlob, flags, catalogPage,
            catalogPage > 0 ? _channel.ReadPageShared(catalogPage).Data : default,
            reused ? held!.Metadata : null);
        return definition;
    }

    /// <summary>A stored query from its <c>MSysObjects</c> row: rebuilt from its own MSysQueries rows, keyed by the
    /// row's <c>Id</c>. Null when it has none to rebuild from.</summary>
    private StoredQuery? ReadQuery(int id)
    {
        if (FindTable("MSysQueries") is not { } mq) return null;

        var columns = mq.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
        int oid = columns["ObjectId"];
        List<object?[]> queryRows = [.. new Table(_channel, mq, this, databaseCollation: null).RowsWhere([oid], r => r[oid] is int o && o == id)
            .Select(r => r.Values)];
        return ReadQuery(queryRows, columns);
    }

    private static StoredQuery? ReadQuery(List<object?[]> queryRows, Dictionary<string, int> columns)
    {
        if (queryRows.Count == 0) return null;
        int attr = columns["Attribute"], expr = columns["Expression"], flag = columns["Flag"],
            n1 = columns["Name1"], n2 = columns["Name2"], order = columns["Order"], lvExtra = columns["LvExtra"];

        // Reconstruct it: an action query → its readback, otherwise a SELECT → its view SQL.
        // The Attribute=1 row is the OPERATION row and its Flag is the query KIND, of which SELECT (1) is one
        // value -- so the row's presence does not make a query an action query. Access writes it on plain
        // SELECTs as well as on action queries, and it writes no such row at all for others (both shapes are
        // common in the wild), which is why the kind has to be read rather than inferred from the row.
        object?[]? operation = queryRows.FirstOrDefault(r => IsAttribute(r[attr], QueryAttribute.Operation));
        QueryOperation kind = operation?[flag] is short k ? (QueryOperation)k : QueryOperation.Select;
        StoredQuery query = operation is not null && kind != QueryOperation.Select
            ? ReconstructAction(queryRows, attr, expr, flag, n1, n2, order, lvExtra)
            : Reconstruct(queryRows, attr, expr, flag, n1, n2, order, lvExtra) is { } sql
                ? new StoredQuery(sql, null, IsAction: false)
                : new StoredQuery(null,
                    "The stored SELECT is not rebuilt by LibRed: it has complex-type data or neither a source nor columns.",
                    IsAction: false);

        // The declared parameters (Attribute=2 rows), in declaration order, for EXECUTE positional binding.
        // Each row's Flag is the parameter's Jet type code (0 for Access's untyped parameter).
        var parameters = RowsOf(queryRows, attr, order, QueryAttribute.Parameter)
            .Where(r => r[n1] is string)
            .Select(r =>
            {
                JetDataType? parameterType = r[flag] is short f and not 0 ? (JetDataType)(byte)f : null;
                // The declared facets ride in LvExtra: a length for text, precision and scale packed
                // together for a decimal.
                var (size, precision, scale) = parameterType is { } t
                    ? StoredQuery.UnpackParameterFacets(t, r[lvExtra] as int?)
                    : (null, null, null);
                return new StoredQueryParameter(DeclaredParameterName((string)r[n1]!), parameterType, size, precision, scale);
            })
            .ToList();
        return query with { Parameters = parameters, IsView = kind == QueryOperation.Select && parameters.Count == 0 };
    }

    /// <summary>The <c>MSysObjects</c> id of the object of <paramref name="type"/> named <paramref name="name"/>,
    /// or null when there is none.</summary>
    /// <remarks>Every object is the row of that name in its kind's container (system-catalog §11), so it is sought
    /// there (<see cref="FindObjectRow"/>). Tables and queries share the Tables container, relationships have the
    /// Relationships one and the database objects the Databases one, all constants; any other container is itself a
    /// row under the root, found by its name.</remarks>
    internal int? FindObjectId(string name, ObjectType type)
    {
        TableDefinition mo = MSysObjects;
        var columns = mo.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
        int idIdx = columns["Id"], typeIdx = columns["Type"];

        int? container = type switch
        {
            ObjectType.Table or ObjectType.Query or ObjectType.LinkedTable => JetCatalog.ObjectContainerParentId,
            ObjectType.Relationship or ObjectType.CheckConstraint => JetCatalog.RelationshipContainerParentId,
            ObjectType.Database or ObjectType.DatabaseDocument => JetCatalog.DatabaseContainerParentId,
            ObjectType.Container => JetCatalog.ContainerParentId,
            _ => (type switch
            {
                ObjectType.User => "SysRel",
                ObjectType.Module => "Modules",
                ObjectType.Report => "Reports",
                ObjectType.Macro => "Scripts",
                ObjectType.Form => "Forms",
                _ => null,
            }) is { } containerName
                && FindObjectRow(JetCatalog.ContainerParentId, containerName, mo) is { } containerRow
                    ? Convert.ToInt32(containerRow.Values[idIdx], CultureInfo.InvariantCulture)
                    : null,
        };
        return container is { } parent && FindObjectRow(parent, name, mo) is { } row && row.Values[typeIdx] is short t && (ObjectType)t == type
            ? Convert.ToInt32(row.Values[idIdx], CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>The <c>MSysObjects</c> row named <paramref name="name"/> in <paramref name="container"/>, or null.
    /// Sought through MSysObjects' unique <c>(ParentId, Name)</c> index. The seek can over-return on a text key, so the
    /// name is checked again on what it finds.</summary>
    internal (RowId Id, object?[] Values)? FindObjectRow(int container, string name, TableDefinition? definition = null)
    {
        TableDefinition mo = definition ?? MSysObjects;
        int parentIndex = mo.RequireColumn("ParentId").Index, nameIndex = mo.RequireColumn("Name").Index;
        if (!mo.Indexes.Any(i => i.Columns is [{ Column.Index: var parent }, { Column.Index: var named }]
                && parent == parentIndex && named == nameIndex))
            throw new InvalidDataException("MSysObjects has no (ParentId, Name) index.");

        foreach (var row in new Table(_channel, mo, this, databaseCollation: null).RowsWithKey([parentIndex, nameIndex], [container, name], Matches))
            return row;
        return null;

        bool Matches(object?[] row) => row[parentIndex] is int p && p == container
            && Names.Equals(row[nameIndex] as string, name);
    }

    /// <summary>A catalog table the caller cannot proceed without — <c>MSysObjects</c>, <c>MSysACEs</c> and
    /// the rest. Their absence is a broken database rather than a case to handle, so this throws where
    /// <see cref="FindTable"/> returns null.</summary>
    public TableDefinition RequireTable(string name) =>
        FindTable(name) ?? throw new InvalidOperationException($"{name} catalog table was not found.");

    // Keyed by the column sought and the name sought in it, compared as names are (Names): µ and Μ are two tables.
    private readonly Dictionary<string, RelationshipSet> _relationships;

    /// <summary>Catalog data-page identities, including the page set so additions cannot hide behind an
    /// unchanged old page. The same validation serves the object directory and relationship rows.</summary>
    private sealed class CatalogRows
    {
        private readonly int _definitionPage;
        private Dictionary<int, ReadOnlyMemory<byte>> _images = [];
        internal readonly HashSet<int> DataPages = [];

        internal CatalogRows(PageChannel channel, TableDefinition definition)
        {
            _definitionPage = definition.DefinitionPage;
            foreach (int page in new UsageMap(channel, definition).DataPages(_images))
            {
                DataPages.Add(page);
                _images[page] = channel.ReadPageShared(page).Data;
            }
        }

        internal bool Matches(PageChannel channel, TableDefinition definition)
        {
            if (_definitionPage != definition.DefinitionPage) return false;
            // The existing usage-map reader recorded the TDEF, map holder and reference bitmap pages too.
            // A new data page changes one of those images, so validating the captured set needs no map scan.
            List<(int Page, ReadOnlyMemory<byte> Image)>? replacements = null;
            foreach (var image in _images)
            {
                ReadOnlyMemory<byte> current = channel.ReadPageShared(image.Key).Data;
                if (current.Equals(image.Value)) continue;
                // Eviction or an external page refresh can replace an image without changing its bytes.
                // Preserve decoded DDL in that case and adopt the new identities after validating the set.
                if (!current.Span.SequenceEqual(image.Value.Span))
                {
                    if (DataPages.Contains(image.Key)) return false;
                    // ACE can share a usage-map holder between tables. Changes to another map, or to
                    // catalog counters, need not change these rows. Reuse the existing map reader to
                    // validate the page set rather than duplicating its record/bitmap parser here.
                    var refreshed = new CatalogRows(channel, definition);
                    if (!DataPages.SetEquals(refreshed.DataPages)) return false;
                    foreach (int page in DataPages)
                        if (!_images[page].Span.SequenceEqual(refreshed._images[page].Span)) return false;
                    _images = refreshed._images;
                    return true;
                }
                (replacements ??= []).Add((image.Key, current));
            }
            if (replacements is not null)
                foreach (var replacement in replacements) _images[replacement.Page] = replacement.Image;
            return true;
        }
    }

    private sealed record RelationshipSet(IReadOnlyList<ForeignKey> Rows, CatalogRows Image,
        TableDefinition.DdlMetadata? Metadata, Dictionary<string, TableDefinition.DdlMetadata?> Tables)
    {
        internal long ImageGeneration { get; set; } = -1;
    }

    /// <summary>The relationships in <c>MSysRelationships</c> — all of them, or only those whose <paramref name="keyColumn"/>
    /// (<c>szObject</c>, <c>szReferencedObject</c> or <c>szRelationship</c>) is <paramref name="key"/>, sought through
    /// that column's index. MSysRelationships and each child are found by name, as any table is.</summary>
    private IReadOnlyList<ForeignKey> LoadRelationships(string? keyColumn = null, string? key = null)
    {
        if (FindTable("MSysRelationships") is not { } def) return [];
        string cacheKey = keyColumn + "\0" + key;
        long generation = _channel.InTransaction ? -1 : _channel.ImageGeneration;
        if (_relationships.TryGetValue(cacheKey, out RelationshipSet? cached)
            && ReferenceEquals(cached.Metadata, def.Metadata))
        {
            if (generation >= 0 && cached.ImageGeneration == generation) return cached.Rows;
            // These are catalog rows, not the child/parent tables' data. Ordinary row writes leave these
            // images alone; even a negative FK lookup survives them. Map dependencies catch new pages.
            bool same = cached.Image.Matches(_channel, def);
            if (same)
            {
                foreach (var table in cached.Tables)
                    if (!ReferenceEquals(FindTable(table.Key)?.Metadata, table.Value)) { same = false; break; }
                if (same)
                {
                    cached.ImageGeneration = generation;
                    return cached.Rows;
                }
            }
        }

        // Every column below is read as its own type. One of another type — a damaged type byte — leaves no
        // relationship readable, as ACE's foreign-key list fails "Cannot perform this operation" on it while every
        // table still reads (measured, MSysRelationships.szColumn's type byte made 0x0D).
        if (MSysRelationshipsColumns.FirstOrDefault(c => def.FindColumn(c.Name)?.Type != c.Type) is { } retyped)
            throw new InvalidDataException(
                $"MSysRelationships.{retyped.Name} is not {retyped.Type}: the relationships cannot be read.");
        var catalogRows = new CatalogRows(_channel, def);
        var columns = def.Columns.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
        int nameIdx = columns["szRelationship"], childTableIdx = columns["szObject"], childColumnIdx = columns["szColumn"],
            parentTableIdx = columns["szReferencedObject"], parentColumnIdx = columns["szReferencedColumn"],
            orderIdx = columns["icolumn"], flagsIdx = columns["grbit"];
        var dependencies = new Dictionary<string, TableDefinition.DdlMetadata?>(Names);

        // One row per column; group by relationship name and order columns by icolumn.
        var groups = new Dictionary<string, (string Child, string Parent, RelationshipFlags Flags,
            List<(int Order, string Column, string ReferencedColumn)> Columns)>();

        var relationships = new Table(_channel, def, this, databaseCollation: null);
        int keyIdx = keyColumn is null ? -1 : columns[keyColumn];
        // No owned data page means no row can exist. The captured map dependencies still detect the
        // first relationship added later; a cached/live row count is never used to make this decision.
        IEnumerable<object?[]> rows = catalogRows.DataPages.Count == 0 ? [] : key is null ? relationships.Rows()
            : relationships.RowsWithKey([keyIdx], [key],
                r => Names.Equals(r[keyIdx] as string, key)).Select(r => r.Values);
        foreach (object?[] row in rows)
        {
            // A null where a value belongs, as ACE reads it (measured, one row's column made NULL): a row naming no
            // child or parent table is left out of the foreign-key list; a null name, flags, column order or column
            // is listed all the same, as empty and zero.
            if (row[childTableIdx] is not string childTable || row[parentTableIdx] is not string parentTable) continue;
            string name = row[nameIdx] as string ?? "";
            if (!groups.TryGetValue(name, out var g))
            {
                g = (childTable, parentTable, (RelationshipFlags)(row[flagsIdx] as int? ?? 0), []);
                groups[name] = g;
            }
            g.Columns.Add((row[orderIdx] as int? ?? 0, row[childColumnIdx] as string ?? "",
                           row[parentColumnIdx] as string ?? ""));
        }

        IReadOnlyList<ForeignKey> result = groups
            .Select(kvp =>
            {
                // The actions come from the child's relationship block in its TDEF (0x15/0x16), not from grbit:
                // made to disagree, ACE cascades by the block (measured against ACE). grbit answers only for a
                // relationship with no block — an unenforced one, which has nothing to cascade.
                if (!dependencies.TryGetValue(kvp.Value.Child, out TableDefinition.DdlMetadata? child))
                    dependencies[kvp.Value.Child] = child = FindTable(kvp.Value.Child)?.Metadata;
                LogicalIndexDef? block = OutgoingBlock(child?.LogicalIndexes, kvp.Key);
                RelationshipFlags flags = kvp.Value.Flags;
                return new ForeignKey(
                    kvp.Key,
                    kvp.Value.Child,
                    kvp.Value.Parent,
                    kvp.Value.Columns.OrderBy(x => x.Order).Select(x => (x.Column, x.ReferencedColumn)).ToList().AsReadOnly(),
                    IsEnforced: !flags.HasFlag(RelationshipFlags.DontEnforce),
                    CascadeUpdate: block is null
                        ? flags.HasFlag(RelationshipFlags.UpdateCascade)
                        : block.UpdateAction == RelationshipAction.Cascade,
                    CascadeDelete: block is null
                        ? flags.HasFlag(RelationshipFlags.DeleteCascade)
                        : block.DeleteAction == RelationshipAction.Cascade,
                    DeleteSetNull: block is null
                        ? flags.HasFlag(RelationshipFlags.DeleteSetNull)
                        : block.DeleteAction == RelationshipAction.SetNull,
                    IsOneToOne: flags.HasFlag(RelationshipFlags.OneToOne));
            })
            .ToList().AsReadOnly();
        foreach (ForeignKey relationship in result)
        {
            if (!dependencies.ContainsKey(relationship.ReferencedTable))
                dependencies[relationship.ReferencedTable] = FindTable(relationship.ReferencedTable)?.Metadata;
        }
        if (_relationships.Count >= 64 && !_relationships.ContainsKey(cacheKey))
            _relationships.Remove(_relationships.Keys.First());
        _relationships[cacheKey] = new RelationshipSet(result, catalogRows, def.Metadata, dependencies)
        {
            ImageGeneration = _channel.InTransaction ? -1 : _channel.ImageGeneration
        };
        return result;
    }

    /// <summary>Rebuilds, from its MSysQueries rows, the executable SQL of a stored query whose operation row is not
    /// SELECT. Handles every kind whose statement LibRed's engine can run — CREATE/DROP TABLE, INSERT (from VALUES or
    /// from a SELECT), UPDATE, DELETE, make-table and UNION, the one of them that is not an action query; the rest
    /// return an unsupported reason.</summary>
    private static StoredQuery ReconstructAction(
        List<object?[]> rows, int attr, int expr, int flag, int n1, int n2, int order, int lvExtra)
    {
        object?[]? action = rows.FirstOrDefault(r => IsAttribute(r[attr], QueryAttribute.Operation));
        if (action is null) return new StoredQuery(null, "The stored action query has no action row.");

        var kind = (QueryOperation)(action[flag] is short f ? f : (short)0);
        if (kind == QueryOperation.Ddl)
            // The whole DDL statement is in Expression (Access stored it with a leading space).
            return new StoredQuery((action[expr] as string)?.TrimStart(), null);
        if (kind == QueryOperation.PassThrough)
            // The connection string is the operation row's Name1 and the server's SQL its Expression, with no other
            // row (verified vs DAO). Read, but not run: the SQL is not Jet's.
            return new StoredQuery(null, "Pass-through stored queries are not executed by LibRed yet.")
            {
                Connect = action[n1] as string,
                PassThroughSql = action[expr] as string,
            };

        // Every remaining kind keeps its sources, predicate and declared parameters where a SELECT keeps them,
        // so they are read the same way. A query with no FROM source at all is an INSERT … VALUES, which has
        // none by definition.
        var source = BuildFromClause(rows, attr, expr, flag, n1, n2, order);
        string? where = source is { } s ? WhereClause(rows, attr, expr, order, s.Extra) : null;
        string Where() => where is null ? "" : $" WHERE {where}";
        var columns = RowsOf(rows, attr, order, QueryAttribute.Column);
        string declared = ParametersClause(rows, attr, flag, n1, order, lvExtra);
        // The SELECT of a make-table or an append query keeps its DISTINCT, DISTINCTROW and TOP on the same option
        // row a view does, and reads back the same way; WITH OWNERACCESS OPTION ends every kind of statement, as
        // it ends a SELECT.
        (string selecting, string owner, QueryOptions options) = SelectOptions(rows, attr, flag, n1, order);
        // An append's or a make-table's IN externaldatabase is on its operation row: the path in Name2, a type or
        // connect string in Expression (verified vs ACE). No other kind keeps one there.
        string Into() => action[n2] is not null || action[expr] is not null
            ? $" {new ExternalDatabaseSpec(action[n2] as string, action[expr] as string).Text}" : "";

        switch (kind)
        {
            case QueryOperation.Append:
                {
                    string target = Quote(action[n1] as string ?? "");
                    // A literal-value column (Flag 0x8000) is an INSERT … VALUES; a Flag-0 one is a value of the
                    // query's own SELECT, which makes it an INSERT … SELECT. Both name the target column in Name2 and
                    // hold the value's text in Expression — when the statement lists its target columns. One that
                    // does not leaves Name2 empty: its VALUES fill the table's columns in order, and its SELECT is
                    // stored as a view's is, each value's output name in Name1 and `SELECT *` with no column rows at
                    // all; ACE fills the targets by those names (verified), and so does the statement rebuilt from
                    // them.
                    // The IN externaldatabase follows the column list; ACE refuses it before one.
                    string targetColumns = (columns.Any(r => r[n2] is not null)
                        ? $" ({string.Join(", ", columns.Select(r => Quote(r[n2] as string ?? "")))})" : "") + Into();

                    if (columns.Count > 0 && columns.All(r => r[flag] is short cf && cf == StoredQuery.AppendValueFlag))
                        return source is null
                            ? new StoredQuery(
                                $"{declared}INSERT INTO {target}{targetColumns} VALUES ({string.Join(", ", columns.Select(r => r[expr] as string ?? "NULL"))}){owner}", null)
                            : new StoredQuery(null, "An append query cannot take both literal values and a source.");

                    return SelectText(rows, attr, expr, flag, n1, n2, order, into: "") is { } select
                        ? new StoredQuery($"{declared}INSERT INTO {target}{targetColumns} {select}", null)
                        : new StoredQuery(null, "An append query with no columns is not executed by LibRed.");
                }

            case QueryOperation.Update when source is { } updateSource:
                {
                    // One column row per assignment: Name2 is the target column — qualified when the update runs
                    // over a join — and Expression is the new value.
                    if (columns.Count == 0)
                        return new StoredQuery(null, "An update query with no assignments is not executed by LibRed.");
                    string assignments = string.Join(", ",
                        columns.Select(r => $"{Qualified(r[n2] as string ?? "")} = {r[expr] as string ?? "NULL"}"));
                    return new StoredQuery($"{declared}UPDATE {updateSource.From} SET {assignments}{Where()}{owner}", null);
                }

            case QueryOperation.Delete when source is { } deleteSource:
                {
                    // Access writes `DELETE <table>.* FROM …` when the query names the table's columns and
                    // `DELETE * FROM …` when it doesn't; the column rows hold that `<table>.*` verbatim, and any
                    // column the designer lists beside it or instead (`DELETE t.c FROM t`), one row each.
                    string what = columns.Count > 0 ? string.Join(", ", columns.Select(r => r[expr] as string ?? "")) : "*";
                    return new StoredQuery($"{declared}DELETE {what} FROM {deleteSource.From}{Where()}{owner}", null);
                }

            // The target is on the action row, with the IN externaldatabase it is made in.
            case QueryOperation.MakeTable when source is not null:
                return new StoredQuery(
                    $"{declared}{SelectText(rows, attr, expr, flag, n1, n2, order, into: $" INTO {Quote(action[n1] as string ?? "")}{Into()}")}", null);

            case QueryOperation.Crosstab when source is { } crosstabSource:
                {
                    // The TRANSFORM value is the column row of Flag 0, the headings those of Flag 2 and the PIVOT clause,
                    // its IN list included, the one of Flag 1; the GROUP BY rows of Flag 2 are the SELECT's own, and the
                    // one of Flag 1 the pivot field again (verified vs ACE).
                    List<object?[]> OfFlag(QueryAttribute attribute, short wanted) =>
                        [.. RowsOf(rows, attr, order, attribute).Where(r => r[flag] is short f && f == wanted)];
                    if (OfFlag(QueryAttribute.Column, 0) is not [{ } value] || OfFlag(QueryAttribute.Column, CrosstabPivot) is not [{ } pivot])
                        return new StoredQuery(null, "A crosstab stored query without its TRANSFORM value and PIVOT is not executed by LibRed.",
                            IsAction: false);
                    string headings = string.Join(", ", OfFlag(QueryAttribute.Column, CrosstabHeading).Select(r => OutputColumn(r, expr, n1)));
                    string groupBy = string.Join(", ", OfFlag(QueryAttribute.GroupBy, CrosstabHeading).Select(r => r[expr] as string ?? ""));
                    return new StoredQuery(
                        $"{declared}TRANSFORM {OutputColumn(value, expr, n1)} SELECT {selecting}{headings} FROM {crosstabSource.From}{Where()} "
                        + $"GROUP BY {groupBy}{OrderByClause(rows, attr, expr, n1, order)} PIVOT {pivot[expr] as string}{owner}",
                        null, IsAction: false);
                }

            case QueryOperation.Union:
                {
                    // Two segment rows: the text before the query's last UNION and the term after it — ACE stores
                    // `A UNION B UNION ALL C` as `A UNION B ` and `C` — and the option row's Distinct bit, which makes
                    // that last UNION drop duplicates (verified).
                    if (RowsOf(rows, attr, order, QueryAttribute.Table).Select(r => r[expr] as string).ToList()
                        is not [{ } first, { } second])
                        return new StoredQuery(null, "A UNION stored query without its two segments is not executed by LibRed.",
                            IsAction: false);
                    return new StoredQuery(
                        $"{declared}{first.TrimEnd()} UNION {((options & QueryOptions.Distinct) == 0 ? "ALL " : "")}{second}{OrderByClause(rows, attr, expr, n1, order)}{owner}",
                        null, IsAction: false);
                }
        }

        // Everything else is stored but not executed. Name the kind: "not supported" that doesn't say what it
        // is leaves a caller no way to tell an unimplemented feature from an unreadable file.
        string reason = kind switch
        {
            QueryOperation.Update or QueryOperation.Delete or QueryOperation.MakeTable =>
                "The stored action query names no table.",
            QueryOperation.Crosstab => "The stored crosstab query names no table.",
            _ => $"Kind-{(short)kind} stored queries are not executed by LibRed yet.",
        };
        return new StoredQuery(null, reason);
    }

    /// <summary>Whether an <c>MSysQueries.Attribute</c> value is <paramref name="attribute"/>.</summary>
    private static bool IsAttribute(object? value, QueryAttribute attribute) =>
        value is byte b && (QueryAttribute)b == attribute;

    /// <summary>A stored query's rows of one <paramref name="attribute"/>, in their stored order.</summary>
    private static List<object?[]> RowsOf(List<object?[]> rows, int attr, int order, QueryAttribute attribute) =>
        [.. rows.Where(r => IsAttribute(r[attr], attribute)).OrderBy(r => StoredQuery.UnpackOrder(r[order]))];

    /// <summary>The keywords a query's option rows put after SELECT — DISTINCTROW or DISTINCT, then TOP n
    /// [PERCENT] — and the <c>WITH OWNERACCESS OPTION</c> that ends the statement, or empty strings; and the option
    /// bits themselves.</summary>
    private static (string Selecting, string OwnerAccess, QueryOptions Options) SelectOptions(
        List<object?[]> rows, int attr, int flag, int n1, int order)
    {
        // The option bits are cumulative and can share one row, so test each as a bit across all of them.
        List<object?[]> optionRows = RowsOf(rows, attr, order, QueryAttribute.Option);
        var options = QueryOptions.None;
        foreach (object?[] r in optionRows)
            if (r[flag] is short o) options |= (QueryOptions)o;

        // DISTINCT and DISTINCTROW are separate bits and separate keywords: DISTINCT dedupes output rows,
        // DISTINCTROW dedupes by the underlying contributing rows. Emitting one for the other changes results.
        // TOP n: an option row with the TOP bit; the count is in Name1. The PERCENT bit rides alongside it (48 =
        // TOP PERCENT), and dropping it turns "TOP 10 PERCENT" into "TOP 10" -- silently wrong.
        string? top = optionRows.Where(r => r[flag] is short f && ((QueryOptions)f & QueryOptions.Top) != 0)
            .Select(r => r[n1] as string).FirstOrDefault();
        string selecting = ((options & QueryOptions.DistinctRow) != 0 ? "DISTINCTROW "
                : (options & QueryOptions.Distinct) != 0 ? "DISTINCT " : "")
            + (top is null ? "" : $"TOP {top} {((options & QueryOptions.Percent) != 0 ? "PERCENT " : "")}");
        return (selecting, (options & QueryOptions.OwnerAccess) != 0 ? " WITH OWNERACCESS OPTION" : "", options);
    }

    /// <summary>A query's <c> GROUP BY …</c> and <c> HAVING …</c> clauses, each empty when it has none. HAVING is a
    /// single row holding the predicate verbatim, carrying no flag of its own.</summary>
    private static string GroupingClauses(List<object?[]> rows, int attr, int expr, int order)
    {
        var groupBy = RowsOf(rows, attr, order, QueryAttribute.GroupBy).Select(r => r[expr] as string ?? "").ToList();
        string? having = RowsOf(rows, attr, order, QueryAttribute.Having)
            .Select(r => r[expr] as string).FirstOrDefault(s => !string.IsNullOrEmpty(s));
        return (groupBy.Count > 0 ? $" GROUP BY {string.Join(", ", groupBy)}" : "")
            + (having is null ? "" : $" HAVING {having}");
    }

    /// <summary>An output column row as a select list writes it: Expression, and Name1, when present, its alias.</summary>
    private static string OutputColumn(object?[] row, int expr, int n1) =>
        (row[n1] as string) is { } alias ? $"{row[expr] as string} AS {Quote(alias)}" : row[expr] as string ?? "";

    /// <summary>Bracket-quotes a stored name, so one with a space in it survives.</summary>
    private static string Quote(string name) => $"[{name}]";

    /// <summary>Bracket-quotes a name that may already be table-qualified, quoting each part — a stored
    /// assignment names its target as <c>Orders.ShipCountry</c> when the update runs over a join, and
    /// quoting that whole string would make it one nonexistent column. A part Access stored quoted already
    /// (<c>COMBINED.[temp 2 for pasta]</c>, verified) is kept as it is, and a dot inside one splits nothing.</summary>
    private static string Qualified(string name)
    {
        var parts = new List<string>();
        int start = 0;
        char? closing = null;
        for (int i = 0; i < name.Length; i++)
        {
            if (closing is { } end)
            {
                if (name[i] == end) closing = null;
            }
            else if (name[i] is '[') closing = ']';
            else if (name[i] is '`') closing = '`';
            else if (name[i] is '.')
            {
                parts.Add(name[start..i]);
                start = i + 1;
            }
        }
        parts.Add(name[start..]);
        return string.Join(".", parts.Select(p => p is ['[', .., ']'] or ['`', .., '`'] ? p : Quote(p)));
    }

    /// <summary>
    /// A stored query's FROM clause, and the join conditions that could not go in it. Access stores a query's
    /// sources the same way whatever its kind — one <c>0x05</c> row per table and one <c>0x07</c> per join
    /// condition, flat, with no grouping — so a SELECT, an UPDATE, a DELETE and an append-from-SELECT all
    /// rebuild their sources through here. Null when the query names no table at all.
    /// </summary>
    private static (string From, List<string> Extra)? BuildFromClause(
        List<object?[]> rows, int attr, int expr, int flag, int n1, int n2, int order)
    {
        // A derived-table source has its subquery SQL in Expression and no Name1; a named table uses Name1.
        var tables = RowsOf(rows, attr, order, QueryAttribute.Table)
            .Select(r => (Table: r[n1] as string ?? "", Alias: r[n2] as string, Sub: r[n1] is null ? r[expr] as string : null)).ToList();
        if (tables.Count == 0) return null;
        var joins = RowsOf(rows, attr, order, QueryAttribute.Join)
            .Select(r => (Cond: r[expr] as string ?? "", Kind: r[flag] is short f ? (ViewJoinType)f : ViewJoinType.Inner,
                          Left: r[n1] as string ?? "", Right: r[n2] as string ?? "")).ToList();

        static string Ident(string s) => $"[{s}]";
        static string Render((string Table, string? Alias, string? Sub) t) =>
            t.Sub is { } sub ? $"({sub}) AS {Ident(t.Alias!)}"
            : t.Alias is not null && !string.Equals(t.Alias, t.Table, StringComparison.OrdinalIgnoreCase)
                ? $"{Ident(t.Table)} AS {Ident(t.Alias)}" : Ident(t.Table);
        string Key((string Table, string? Alias, string? Sub) t) => t.Alias ?? t.Table;

        // Build a JOIN chain by a spanning walk: only add a join once one of its two tables is already in
        // scope, bringing the other into scope (so a flat set of joins from a nested source rebuilds a valid
        // left-deep tree). If the new table is the condition's *left* side, a LEFT/RIGHT join flips.
        var from = new System.Text.StringBuilder(Render(tables[0]));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Key(tables[0]) };
        var pending = joins.ToList();
        for (bool progress = true; progress;)
        {
            progress = false;
            for (int i = 0; i < pending.Count; i++)
            {
                var j = pending[i];
                bool leftIn = used.Contains(j.Left), rightIn = used.Contains(j.Right);
                if (leftIn == rightIn) continue; // both already joined (extra condition) or neither reachable yet
                string newKey = leftIn ? j.Right : j.Left;
                int ti = tables.FindIndex(t => string.Equals(Key(t), newKey, StringComparison.OrdinalIgnoreCase));
                if (ti < 0) continue;

                ViewJoinType kind = leftIn ? j.Kind : j.Kind switch // flip on reversed order
                {
                    ViewJoinType.Left => ViewJoinType.Right,
                    ViewJoinType.Right => ViewJoinType.Left,
                    _ => j.Kind,
                };
                string kw = kind switch { ViewJoinType.Left => "LEFT", ViewJoinType.Right => "RIGHT", _ => "INNER" };
                from.Append(CultureInfo.InvariantCulture, $" {kw} JOIN {Render(tables[ti])} ON {j.Cond}");
                used.Add(newKey);
                pending.RemoveAt(i);
                progress = true;
                break;
            }
        }
        // Any tables the joins didn't reach are comma (cross) joins.
        foreach (var t in tables.Where(t => !used.Contains(Key(t))))
            from.Append(CultureInfo.InvariantCulture, $", {Render(t)}");

        // The 0x04 row is the FROM's IN externaldatabase: the path in Name1, a type or connect string in Expression.
        if (RowsOf(rows, attr, order, QueryAttribute.Connect).FirstOrDefault() is { } connect)
            from.Append(' ').Append(new ExternalDatabaseSpec(connect[n1] as string, connect[expr] as string).Text);

        // Joins whose two tables were both already in scope become extra WHERE conditions (a cyclic graph).
        return (from.ToString(), pending.Select(j => j.Cond).ToList());
    }

    /// <summary>The name a stored parameter binds to, from the name ACE stored — which is the name as declared, its
    /// brackets included: <c>[@firstName]</c> binds as <c>@firstName</c>. A form control is declared as a chain,
    /// <c>[Forms]![frmSelector]![txtTo]</c>, and binds as its parts undelimited and joined by bangs,
    /// <c>Forms!frmSelector!txtTo</c>, a period counting as a bang; the parser names a reference to it the same
    /// way. A period or bang inside delimiters is part of the name.</summary>
    private static string DeclaredParameterName(string declared)
    {
        var parts = new List<string>();
        var part = new System.Text.StringBuilder();
        char close = '\0';
        foreach (char c in declared)
        {
            if (close != '\0')
            {
                if (c == close) close = '\0';
                else part.Append(c);
            }
            else if (c is '[' or '`') close = c == '[' ? ']' : '`';
            else if (c is '!' or '.') { parts.Add(part.ToString()); part.Clear(); }
            else part.Append(c);
        }
        parts.Add(part.ToString());
        return string.Join('!', parts);
    }

    /// <summary>The leading <c>PARAMETERS name Type, …;</c> clause a query with declared parameters (its
    /// <c>0x02</c> rows: Name1=name, Flag=Jet type code) is rebuilt with, so the parser lowers references to
    /// those names in the body into engine parameters; empty for a query declaring none. An action query
    /// declares them exactly as a SELECT does.</summary>
    private static string ParametersClause(List<object?[]> rows, int attr, int flag, int n1, int order, int lvExtra)
    {
        var parameters = RowsOf(rows, attr, order, QueryAttribute.Parameter)
            .Select(r => (Name: r[n1] as string, Code: r[flag] is short f ? (byte)f : (byte)0, Extra: r[lvExtra] as int?))
            .Where(p => p.Name is not null)
            // ACE stores the name as declared, its brackets included ('[@firstName]'), and renders it as it stands;
            // LibRed stores it bare. Bracket only a bare one.
            .Select(p => $"{(p.Name!.StartsWith('[') ? p.Name : $"[{p.Name}]")} {AccessTypeName(p.Code)}{Facets(p.Code, p.Extra)}")
            .ToList();

        return parameters.Count == 0 ? "" : $"PARAMETERS {string.Join(", ", parameters)}; ";
    }

    /// <summary>A declared parameter's facets as the type name's suffix — <c>(50)</c> for a text length,
    /// <c>(18,4)</c> for a decimal's precision and scale — so the rebuilt clause declares what was declared.
    /// Empty where the row records none.</summary>
    private static string Facets(byte code, int? lvExtra)
    {
        if (code == 0) return "";   // the untyped parameter, rendered as the keyword Value
        var (size, precision, scale) = StoredQuery.UnpackParameterFacets((JetDataType)code, lvExtra);
        return size is { } length ? $"({length})"
            : precision is { } p ? $"({p},{scale ?? 0})"
            : "";
    }

    /// <summary>The WHERE clause: the query's stored predicate (the <c>0x08</c> row) and any join condition
    /// <see cref="BuildFromClause"/> could not place, ANDed together. The stored predicate is only
    /// parenthesised when something is being ANDed onto it — wrapping a lone predicate adds a paren pair
    /// Access never wrote, which is a needless difference from its own SQL.</summary>
    private static string? WhereClause(List<object?[]> rows, int attr, int expr, int order, List<string> extra)
    {
        string? where = RowsOf(rows, attr, order, QueryAttribute.Where)
            .Select(r => r[expr] as string).FirstOrDefault();

        return where is null ? (extra.Count > 0 ? string.Join(" AND ", extra) : null)
            : extra.Count == 0 ? where
            : string.Join(" AND ", extra.Prepend($"({where})"));
    }

    /// <summary>Rebuilds a simple-SELECT view's SQL from its MSysQueries rows; null if it uses an
    /// attribute we don't reconstruct (a non-simple query).</summary>
    private static string? Reconstruct(
        List<object?[]> rows, int attr, int expr, int flag, int n1, int n2, int order, int lvExtra)
    {
        // Bail out if the query uses attributes beyond a simple SELECT: complex-type data mean this is not a shape we
        // can render. The operation row is allowed because a SELECT may carry one — the caller has already checked
        // that its kind IS SELECT, so reaching here with any other kind is impossible — and so is the 0x04 row, which
        // on a SELECT is its FROM's IN externaldatabase.
        if (rows.Any(r => r[attr] is byte b
                && ((QueryAttribute)b is QueryAttribute.Complex || !Enum.IsDefined((QueryAttribute)b))))
            return null;

        return SelectText(rows, attr, expr, flag, n1, n2, order, into: "") is { } select
            ? ParametersClause(rows, attr, flag, n1, order, lvExtra) + select
            : null;
    }

    /// <summary>A stored SELECT's text from its rows: a view's, or the SELECT of an append or make-table query, the
    /// make-table's <paramref name="into"/> after its columns. Null for one with neither tables nor columns.</summary>
    private static string? SelectText(List<object?[]> rows, int attr, int expr, int flag, int n1, int n2, int order, string into)
    {
        var columns = RowsOf(rows, attr, order, QueryAttribute.Column).Select(r => OutputColumn(r, expr, n1)).ToList();
        // A query with no table rows has no FROM clause, which Access allows and stores this way (`SELECT 1
        // AS n`). One with neither tables nor columns says nothing at all, and is not a query we can rebuild.
        var source = BuildFromClause(rows, attr, expr, flag, n1, n2, order);
        if (source is null && columns.Count == 0) return null;
        // No column rows at all is Access's "SELECT *" -- the shape every auto-generated form/report
        // record-source query takes. Treating it as unreconstructable dropped those queries silently. The option row's
        // output-all-fields bit is that * beside any columns named too (`SELECT *, X`, verified vs ACE).
        (string selecting, string owner, QueryOptions options) = SelectOptions(rows, attr, flag, n1, order);
        if (columns.Count == 0 || (options & QueryOptions.OutputAllFields) != 0) columns.Add("*");
        string? whereClause = WhereClause(rows, attr, expr, order, source?.Extra ?? []);

        var sql = new System.Text.StringBuilder("SELECT ");
        sql.Append(selecting);
        sql.Append(string.Join(", ", columns));
        sql.Append(into);
        if (source is { } from) sql.Append(" FROM ").Append(from.From);
        if (whereClause is not null) sql.Append(" WHERE ").Append(whereClause);
        sql.Append(GroupingClauses(rows, attr, expr, order));
        sql.Append(OrderByClause(rows, attr, expr, n1, order));
        sql.Append(owner);
        return sql.ToString();
    }

    /// <summary>A query's <c> ORDER BY …</c>, empty when it has none: one row per key, Expression = the key and
    /// Name1 = <c>d</c> for descending.</summary>
    private static string OrderByClause(List<object?[]> rows, int attr, int expr, int n1, int order)
    {
        var orderBy = RowsOf(rows, attr, order, QueryAttribute.OrderBy)
            .Select(r => (r[expr] as string ?? "") + (string.Equals(r[n1] as string, "d", StringComparison.OrdinalIgnoreCase) ? " DESC" : ""))
            .Where(s => s.Length > 0).ToList();
        return orderBy.Count > 0 ? $" ORDER BY {string.Join(", ", orderBy)}" : "";
    }

    /// <summary>The Access SQL type name for a stored parameter's Jet type code (inverse of the CREATE TABLE
    /// type mapper), used to render a read-back PARAMETERS clause. Code 0 is not a Jet type at all: it is
    /// Access's untyped parameter, which it renders as the keyword <c>Value</c>.</summary>
    private static string AccessTypeName(byte code) => code == 0 ? "Value" : (JetDataType)code switch
    {
        JetDataType.Boolean => "YESNO",
        JetDataType.Byte => "BYTE",
        JetDataType.Int16 => "SHORT",
        JetDataType.Int32 => "LONG",
        JetDataType.Int64 => "BIGINT",
        JetDataType.Single => "SINGLE",
        JetDataType.Double => "DOUBLE",
        JetDataType.Currency => "CURRENCY",
        JetDataType.DateTime => "DATETIME",
        JetDataType.DateTimeExtended => "DATETIME2",
        JetDataType.Text => "TEXT",
        JetDataType.Memo => "MEMO",
        JetDataType.Guid => "GUID",
        JetDataType.Binary => "BINARY",
        JetDataType.FixedPoint => "DECIMAL",
        JetDataType.Ole => "OLEOBJECT",
        _ => "TEXT",
    };

    /// <summary>ACE's 3011, for an object the connection's catalog names whose definition is no longer in the file.</summary>
    internal static InvalidOperationException Gone(string name) => new(
        $"The Microsoft Access database engine could not find the object '{name}'. Make sure the object exists and "
        + $"that you spell its name and the path name correctly. If '{name}' is not a local object, check your network "
        + "connection or contact the server administrator.");

    /// <summary>Builds a <see cref="TableDefinition"/> straight from a TDEF page, without its catalog row — what every
    /// catalog lookup builds on, and what database creation and an index back-fill use to read a table they
    /// already know the page of.</summary>
    internal TableDefinition ReadTableDefinition(int definitionPage, string name, bool isSystem, out bool reused,
        TableDefinition.DdlMetadata? previous = null)
    {
        // A Jet user's catalog can be behind the file: a table another user has dropped is still named by it until the
        // connection's poll, and its definition page, once read again, is no table's any more. ACE's 3011 (measured:
        // SELECT, INSERT, UPDATE and DELETE alike on a table another connection dropped, until the poll).
        if (_channel.UserNumber is not null
            && PageHeader.ReadType(_channel.ReadPageShared(definitionPage).Span) == PageType.ReleasedTableDefinition)
            throw Gone(name);
        var definition = new TableDefinition { Name = name, IsSystem = isSystem, Names = Names };
        reused = definition.Read(_channel, definitionPage, previous);
        // The catalog reads these three by column name. A page that decodes as a table but lacks one of their
        // columns — page 0's catalog root, or an MSysObjects Id, pointing at another TDEF — is not that table.
        ColumnSpec[]? catalogColumns =
            string.Equals(name, "MSysObjects", StringComparison.OrdinalIgnoreCase) ? MSysObjectsColumns
            : string.Equals(name, "MSysQueries", StringComparison.OrdinalIgnoreCase) ? MSysQueriesColumns
            : string.Equals(name, "MSysRelationships", StringComparison.OrdinalIgnoreCase) ? MSysRelationshipsColumns
            : null;
        if (catalogColumns?.FirstOrDefault(c => definition.FindColumn(c.Name) is null) is { } missing)
            throw new InvalidDataException(
                $"Page {definitionPage}, read as {name}, has no '{missing.Name}' column: it is not the definition of {name}.");
        // ACE will not open a database whose MSysObjects has a calculated column, fixed or variable (measured).
        if (catalogColumns == MSysObjectsColumns && definition.Columns.FirstOrDefault(c => c.IsCalculated) is { } calculated)
            throw new InvalidDataException(
                $"MSysObjects (page {definitionPage}) has a calculated column, '{calculated.Name}'.");
        return definition;
    }


    /// <summary>Inserts the object's <c>MSysObjects</c> row — owner admin, both dates now — maintaining the
    /// table's indexes, including the (ParentId, Name) one Access resolves names through.</summary>
    /// <param name="name">The object's name, unique within its container.</param>
    /// <param name="objectId">A table's is its TDEF page; every other object takes a synthetic negative id.</param>
    /// <param name="type">A table, a query or a relationship.</param>
    /// <param name="parentId">The container the object belongs to.</param>
    /// <param name="flags">Object-class specific; a query's encodes its kind.</param>
    /// <param name="properties">The object's extended properties, if it has any: a table's per-column
    /// DefaultValue/Required and its CHECK constraints all live in this one blob.</param>
    internal void AddObjectRow(
        string name, int objectId, ObjectType type, int parentId, int flags,
        IReadOnlyList<PropertyBlob.Property>? properties = null) =>
        InsertObjectRow(_channel, RequireTable("MSysObjects"), name, objectId, type, parentId, flags,
            SecuritySids.Admin, properties is { Count: > 0 } ? PropertyBlob.Write(properties) : null);

    /// <summary>Inserts one <c>MSysObjects</c> row into <paramref name="msysObjects"/> — both dates now, and
    /// <paramref name="properties"/>, when given, stored as any long value is: inline up to 64 bytes, else packed
    /// onto a shared LvProp page as Access does — maintaining whatever indexes the table has.</summary>
    /// <remarks><paramref name="others"/> gives further columns' values by name — a CHECK's <c>Connect</c>,
    /// <c>Database</c> and <c>ForeignName</c>.</remarks>
    internal static void InsertObjectRow(PageChannel channel, TableDefinition msysObjects, string name, int objectId,
        ObjectType type, int parentId, int flags, byte[]? owner, byte[]? properties,
        IReadOnlyList<(string Column, object? Value)>? others = null)
    {
        DateTime now = DateTime.Now;
        var values = new object?[msysObjects.Columns.Count];
        Set(msysObjects, values, "Id", objectId);
        Set(msysObjects, values, "ParentId", parentId);
        Set(msysObjects, values, "Type", (short)type);
        Set(msysObjects, values, "Name", name);
        Set(msysObjects, values, "Flags", flags);
        if (owner is not null) Set(msysObjects, values, "Owner", owner);
        Set(msysObjects, values, "DateCreate", now);
        Set(msysObjects, values, "DateUpdate", now);
        foreach ((string column, object? value) in others ?? [])
            Set(msysObjects, values, column, value);

        var inserter = new RowInserter(channel, msysObjects, databaseCollation: null);
        if (properties is not null)
            Set(msysObjects, values, "LvProp", inserter.StorePackedLongValue(
                msysObjects.RequireColumn("LvProp").ColumnId, properties));

        // The (ParentId, Name) index is asked for the name under the write's locks, so a name another user has taken
        // since this connection last read the catalog is refused here, as ACE refuses it (measured: a CREATE TABLE of a
        // name another connection created before this one's poll fails with 3010).
        try { inserter.Insert(values, updateIndexes: true); }
        catch (ConstraintViolationException taken) when (!taken.IsPrimaryKey) { throw NameTaken(name, type, parentId); }
    }

    /// <summary>ACE's refusal of an object's name its container already holds: a relationship's or a CHECK's, a
    /// table's, and any other object's.</summary>
    internal static SchemaObjectExistsException NameTaken(string name, ObjectType type, int parentId) =>
        parentId == RelationshipContainerParentId ? SchemaEditor.RelationshipNameTaken(name)
        : new($"{(type == ObjectType.Table ? "Table" : "Object")} '{name}' already exists.", name);

    /// <summary>Inserts one <c>MSysACEs</c> row into <paramref name="msysAces"/>: <paramref name="sid"/>'s
    /// <paramref name="acm"/> on the object, inheritable by what is created in it or not, maintaining whatever
    /// indexes the table has.</summary>
    internal static void InsertAceRow(PageChannel channel, TableDefinition msysAces, int objectId, byte[] sid, int acm,
        bool inheritable)
    {
        var values = new object?[msysAces.Columns.Count];
        Set(msysAces, values, "ACM", acm);
        Set(msysAces, values, "FInheritable", inheritable);
        Set(msysAces, values, "ObjectId", objectId);
        Set(msysAces, values, "SID", sid);
        new RowInserter(channel, msysAces, databaseCollation: null).Insert(values, updateIndexes: true);
    }

    /// <summary>Inserts the object's <c>MSysACEs</c> rows, maintaining the ObjectId index so Access's security
    /// check finds them — without them it warns about permissions on opening the object.</summary>
    /// <remarks>The grants are the ones the object's container passes down, derived as ACE derives them
    /// (verified): the Creator account's inheritable grant becomes the owner's — the admin user, as whom LibRed
    /// creates every object — and every other inheritable grant is copied for its own account, OR'd into the
    /// owner's row when it names the owner's account. The owner's row comes first, the rest in the container's
    /// order. So the masks follow the database: a table's owner gets 0xF00FE where the Tables container grants the
    /// Creator that alone, and 0xFFEFF where it also grants admin 0xFFEFF, as Northwind's does. A complex
    /// column's flat table takes the same rows marked inheritable.</remarks>
    internal void AddPermissionRows(int objectId, int containerId, bool inheritable)
    {
        TableDefinition msysAces = RequireTable("MSysACEs");
        int idIndex = msysAces.RequireColumn("ObjectId").Index, sidIndex = msysAces.RequireColumn("SID").Index;
        int acmIndex = msysAces.RequireColumn("ACM").Index, inheritIndex = msysAces.RequireColumn("FInheritable").Index;
        (byte[] owner, _, byte[] creator) = SecuritySids;

        var grants = new List<(byte[] Sid, int Acm)>();
        var aces = new Table(_channel, msysAces, this, databaseCollation: null);
        foreach (object?[] row in aces.Rows(aces.DecodeOnly([idIndex, sidIndex, acmIndex, inheritIndex])))
        {
            if (row[idIndex] is not int id || id != containerId || row[inheritIndex] is not true) continue;
            byte[] sid = (byte[])row[sidIndex]!;
            if (sid.AsSpan().SequenceEqual(creator)) sid = owner;
            int at = grants.FindIndex(g => g.Sid.AsSpan().SequenceEqual(sid));
            if (at < 0) grants.Add((sid, (int)row[acmIndex]!));
            else grants[at] = (grants[at].Sid, grants[at].Acm | (int)row[acmIndex]!);
        }

        foreach ((byte[] sid, int acm) in grants.OrderBy(g => g.Sid.AsSpan().SequenceEqual(owner) ? 0 : 1))
            InsertAceRow(_channel, msysAces, objectId, sid, acm, inheritable);
    }

    /// <summary>Puts <paramref name="value"/> in the row slot <paramref name="column"/> occupies.</summary>
    internal static void Set(TableDefinition table, object?[] values, string column, object? value) =>
        values[table.RequireColumn(column).Index] = value;



    internal void CreateView(string name, ViewSpec spec)
    {
        int objectId = AllocateQueryObject(name,
            spec.Union ? QueryDefType.SetOperation : spec.Crosstab is not null ? QueryDefType.Crosstab : QueryDefType.Select);
        AddQueryRows(objectId, spec);
    }

    /// <summary>Persists a stored action query (a non-SELECT CREATE PROCEDURE body) byte-faithfully.</summary>
    internal void CreateActionQuery(string name, ActionQuerySpec spec)
    {
        QueryDefType type = spec.Kind switch
        {
            ActionQueryKind.DataDefinition => QueryDefType.DataDefinition,
            ActionQueryKind.Append => QueryDefType.Append,
            ActionQueryKind.Update => QueryDefType.Update,
            ActionQueryKind.Delete => QueryDefType.Delete,
            ActionQueryKind.MakeTable => QueryDefType.MakeTable,
            _ => throw new NotSupportedException($"Action query kind {spec.Kind} is not stored yet."),
        };
        int objectId = AllocateQueryObject(name, type);
        AddActionRows(objectId, spec);
    }

    /// <summary>
    /// Records a relationship as ACE does (verified): a type-8 <c>MSysObjects</c> object in the Relationships
    /// container, named after it, flags 0, with the next high-bit id — the sequence queries draw from, so the two
    /// interleave, and a dropped one's id is taken again — and its two <c>MSysACEs</c> rows. Refuses a name
    /// another relationship has, as ACE does; a table or query may share it.
    /// </summary>
    internal void CreateRelationshipObject(string name) =>
        AllocateObject(name, ObjectType.Relationship, JetCatalog.RelationshipContainerParentId, flags: 0);

    /// <summary>A stored query's object: its <c>MSysObjects.Flags</c> are <see cref="ObjectAttributes.QueryDef"/>
    /// plus its DAO <paramref name="type"/>.</summary>
    private int AllocateQueryObject(string name, QueryDefType type)
    {
        JetName.Validate(name, "query name");
        _channel.RefuseIfReadOnly(ReadOnlyWrite.DatabaseOrObject);   // before the clash check: a taken name is refused as read-only too
        return AllocateObject(name, ObjectType.Query, JetCatalog.ObjectContainerParentId,
            (int)ObjectAttributes.QueryDef | (int)type);
    }

    /// <summary>
    /// Records a CHECK constraint as ACE does (measured, whole-file diff): a type-9 <c>MSysObjects</c> object in the
    /// Relationships container, with the next high-bit id from the sequence queries and relationships draw on, no
    /// owner and <c>Flags</c> <see cref="ObjectAttributes.QueryDef"/> — the shape of the <c>SingleRecord</c> object
    /// every database is created with — and no <c>MSysACEs</c> rows. <c>Connect</c> holds the expression,
    /// <c>Database</c> <paramref name="reads"/> (see <see cref="SchemaEditor.CheckReadsText"/>), and
    /// <c>ForeignName</c> the table's name ended by a NUL.
    /// </summary>
    internal void CreateCheckObject(string name, string table, string expression, string reads)
    {
        int id = ReserveObjectId(name, ObjectType.CheckConstraint, JetCatalog.RelationshipContainerParentId);
        InsertObjectRow(_channel, RequireTable("MSysObjects"), name, id, ObjectType.CheckConstraint,
            JetCatalog.RelationshipContainerParentId, (int)ObjectAttributes.QueryDef, owner: null, properties: null,
            [("Connect", expression), ("Database", reads), ("ForeignName", table + "\0")]);
    }

    /// <summary>Reserves the next free high-bit object id, checks the name is free, and writes
    /// the MSysObjects row and the MSysACEs rows its container grants it. For a query the <paramref name="flags"/>
    /// distinguish view / append / data-definition.</summary>
    private int AllocateObject(string name, ObjectType type, int parentId, int flags)
    {
        int nextId = ReserveObjectId(name, type, parentId);
        AddObjectRow(name, nextId, type, parentId, flags);
        AddPermissionRows(nextId, parentId, inheritable: false);
        return nextId;
    }

    /// <summary>The next free high-bit object id for an object named <paramref name="name"/> in container
    /// <paramref name="parentId"/>, once the name is found free there.</summary>
    private int ReserveObjectId(string name, ObjectType type, int parentId)
    {
        // A name must be free within the object's own container — the rule MSysObjects' unique (ParentId, Name)
        // index states, and the one ACE applies (measured): a query collides with a table, a query or a linked
        // table, all in the Tables container, and not with a form, report, macro, module, relationship, database
        // document or container; a relationship or CHECK constraint with another relationship or CHECK, and not
        // with a table.
        if (FindObjectRow(parentId, name) is not null) throw NameTaken(name, type, parentId);

        // The next free negative id: one past the highest in use.
        TableDefinition msysObjects = RequireTable("MSysObjects");
        int idIndex = msysObjects.RequireColumn("Id").Index;
        int nextId = JetCatalog.FirstPagelessObjectId;
        var objects = new Table(_channel, msysObjects, this, databaseCollation: null);
        foreach (object?[] row in objects.Rows(objects.DecodeOnly([idIndex])))
            if (row[idIndex] is int id && id < 0 && id >= nextId) nextId = id + 1;
        return nextId;
    }

    private void AddActionRows(int objectId, ActionQuerySpec spec)
    {
        var rows = new QueryRows(_channel, RequireTable("MSysQueries"), objectId);

        AddHeaderRows(rows, spec.Parameters);

        if (spec.Kind == ActionQueryKind.DataDefinition)
        {
            // The whole DDL statement is stored verbatim in one row; Access records it with a leading space.
            // Nothing is decomposed: a data-definition query has no sources, columns or predicate.
            rows.Row(QueryAttribute.Operation, order: 1, flag: (short)QueryOperation.Ddl,
                expression: " " + spec.DdlSql);
            return;
        }

        // The action row carries the kind, and the target table for the two kinds that write into one.
        QueryOperation kind = spec.Kind switch
        {
            ActionQueryKind.Append => QueryOperation.Append,
            ActionQueryKind.Update => QueryOperation.Update,
            ActionQueryKind.Delete => QueryOperation.Delete,
            ActionQueryKind.MakeTable => QueryOperation.MakeTable,
            _ => throw new NotSupportedException($"Action query kind {spec.Kind} is not stored yet."),
        };
        // An append's or a make-table's IN externaldatabase rides on the same row: the path in Name2, a type or
        // connect string in Expression (verified vs ACE).
        void Operation() => rows.Row(QueryAttribute.Operation, order: 1, flag: (short)kind,
            name1: spec.Kind is ActionQueryKind.Append or ActionQueryKind.MakeTable ? spec.TargetTable : null,
            name2: spec.TargetDatabase?.Path, expression: spec.TargetDatabase?.Connect);

        var values = spec.Values ?? [];
        void Columns()
        {
            switch (spec.Kind)
            {
                case ActionQueryKind.Append:
                    // Name2 = target column, Expression = the value; the 0x8000 flag marks an INSERT … VALUES,
                    // where a column fed by the query's own source carries Flag 0. With no target columns listed,
                    // the rows are the SELECT's own, as a view's are (verified vs ACE).
                    if (values.Count == 0)
                        AddColumnRows(rows, spec.Body?.Columns ?? []);
                    for (int i = 0; i < values.Count; i++)
                        rows.Row(QueryAttribute.Column, order: i + 1,
                            flag: spec.Body is null ? StoredQuery.AppendValueFlag : (short)0,
                            expression: values[i].ValueExpression, name2: values[i].Column);
                    break;

                case ActionQueryKind.Update:
                    // One row per SET assignment, stored exactly as an append's columns are.
                    for (int i = 0; i < values.Count; i++)
                        rows.Row(QueryAttribute.Column, order: i + 1, flag: 0,
                            expression: values[i].ValueExpression, name2: values[i].Column);
                    break;

                case ActionQueryKind.Delete:
                    // `DELETE t.* FROM …` keeps that target verbatim in a column row, and a column it names the same
                    // way, one row each (verified vs ACE); `DELETE FROM …` stores no column row at all, and Access
                    // renders it back as `DELETE * FROM …`.
                    for (int i = 0; i < (spec.DeleteTarget?.Count ?? 0); i++)
                        rows.Row(QueryAttribute.Column, order: i + 1, flag: 0, expression: spec.DeleteTarget![i]);
                    break;

                case ActionQueryKind.MakeTable:
                    AddColumnRows(rows, spec.Body?.Columns ?? []);
                    break;
            }
        }

        // The rows go in the statement's own clause order, a FROM's joins before its tables as a view's are
        // (measured by whole-file diff, WholeFileParityProbeTest): INSERT INTO target (…) SELECT … FROM — the
        // operation, the columns, then the source; SELECT … INTO target FROM — the columns, then the operation
        // naming the target, then the source; UPDATE t SET … and DELETE FROM t — the operation, the table, then
        // the assignments.
        switch (spec.Kind)
        {
            case ActionQueryKind.Append:
                Operation();
                Columns();
                AddJoinRows(rows, spec.Body);
                AddSourceRows(rows, spec.Body);
                break;
            case ActionQueryKind.MakeTable:
                Columns();
                Operation();
                AddJoinRows(rows, spec.Body);
                AddSourceRows(rows, spec.Body);
                break;
            default:
                Operation();
                AddSourceRows(rows, spec.Body);
                Columns();
                AddJoinRows(rows, spec.Body);
                break;
        }
        AddWhereRow(rows, spec.Body);
        AddGroupingRows(rows, spec.Body);
        // The option row a view carries: a make-table or append query's DISTINCT and TOP, and any kind's WITH
        // OWNERACCESS OPTION.
        AddOptionRow(rows, spec.Body, spec.OwnerAccess);
    }

    /// <summary>
    /// The query's one <c>0x03</c> option row, when it has an option: DISTINCT, WITH OWNERACCESS OPTION, TOP and PERCENT
    /// are bits of the same row, the TOP count in its Name1 (verified vs ACE: DISTINCT TOP is 18, with the option 22,
    /// and with PERCENT too 54; the option alone is 4; a make-table query's DISTINCT is the same row as a view's). A
    /// UNION always has one: 3, or 1 for UNION ALL.
    /// </summary>
    private static void AddOptionRow(QueryRows rows, ViewSpec? body, bool ownerAccess)
    {
        QueryOptions options = (body?.Union == true || body?.AllFields == true ? QueryOptions.OutputAllFields : QueryOptions.None)
            | (body?.Distinct == true ? QueryOptions.Distinct : QueryOptions.None)
            | (body?.DistinctRow == true ? QueryOptions.DistinctRow : QueryOptions.None)
            | (ownerAccess ? QueryOptions.OwnerAccess : QueryOptions.None)
            | (body?.Top is null ? QueryOptions.None
                : QueryOptions.Top | (body.TopPercent ? QueryOptions.Percent : QueryOptions.None));
        if (options != QueryOptions.None)
            rows.Row(QueryAttribute.Option, order: 1, flag: (short)options,
                name1: body?.Top?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The rows every stored query opens with — the type row, the end row, then its declared parameters
    /// in declaration order — written identically for a view and for an action query.</summary>
    /// <remarks>Once a parameter carrying facets in <c>LvExtra</c> is written, every row after it in the query
    /// carries <c>LvExtra</c> too, as 0 where it has nothing of its own — a later parameter without facets, the
    /// columns, tables, predicates and an action query's rows alike (measured by whole-file diff,
    /// <c>WholeFileParityProbeTest</c>: <c>(who TEXT(20), lim LONG)</c> marks <c>lim</c>'s row, and
    /// <c>(lim LONG, who TEXT(20))</c> leaves <c>lim</c>'s alone).</remarks>
    private static void AddHeaderRows(QueryRows rows, IReadOnlyList<ViewParameterSpec>? parameters)
    {
        rows.Row(QueryAttribute.Type, order: 1, flag: StoredQuery.QueryTypeSelect);
        rows.Row(QueryAttribute.End, order: 1);
        for (int i = 0; i < (parameters?.Count ?? 0); i++)
        {
            ViewParameterSpec p = parameters![i];
            int? facets = StoredQuery.PackParameterFacets((JetDataType)p.TypeCode, p.Size, p.Scale);
            rows.Row(QueryAttribute.Parameter, order: i + 1, flag: p.TypeCode, name1: p.Name, lvExtra: facets);
            if (facets is not null) rows.CarriedLvExtra = 0;
        }
    }

    /// <summary>An ordinary output list, a view's or a make-table query's: Expression = the column, Name1 = its
    /// alias. A bare <c>*</c> is no column row but the option row's output-all-fields bit, beside the rows of whatever
    /// else the list names (verified vs ACE, as a view and as a procedure). A crosstab's TRANSFORM value comes first,
    /// with <c>Flag 0</c>, and its headings carry <c>Flag 2</c> (verified vs ACE).</summary>
    private static void AddColumnRows(QueryRows rows, IReadOnlyList<ViewColumnSpec> columns, ViewCrosstabSpec? crosstab = null)
    {
        int order = 1;
        if (crosstab is not null)
            rows.Row(QueryAttribute.Column, order: order++, flag: 0, expression: crosstab.Value, name1: crosstab.ValueAlias);
        foreach (ViewColumnSpec column in columns)
            rows.Row(QueryAttribute.Column, order: order++, flag: crosstab is null ? (short)0 : CrosstabHeading,
                expression: column.Expression, name1: column.Alias);
    }

    /// <summary>The <c>Flag</c> of a crosstab's row-heading column and GROUP BY rows; its PIVOT's are
    /// <see cref="CrosstabPivot"/>.</summary>
    private const short CrosstabHeading = 2, CrosstabPivot = 1;

    /// <summary>The <c>0x05</c> FROM rows: a named table in Name1 (alias in Name2), or a derived table whose
    /// subquery SQL goes in Expression with Name1 empty — then, for a FROM with an IN externaldatabase, the
    /// <c>0x04</c> row naming that file: the path in Name1, a type or connect string in Expression (verified vs ACE,
    /// written straight after the tables).</summary>
    private static void AddSourceRows(QueryRows rows, ViewSpec? body)
    {
        var tables = body?.Tables ?? [];
        for (int i = 0; i < tables.Count; i++)
            AddSourceRow(rows, tables[i], order: i + 1);
        if (body?.Database is { } database)
            rows.Row(QueryAttribute.Connect, order: 1, expression: database.Connect, name1: database.Path);
    }

    private static void AddSourceRow(QueryRows rows, ViewTableSpec t, int order)
    {
        if (t.SubquerySql is { } sub)
            rows.Row(QueryAttribute.Table, order, expression: sub, name2: t.Alias);
        else
            rows.Row(QueryAttribute.Table, order, name1: t.Table, name2: t.Alias);
    }

    /// <summary>The <c>0x07</c> join rows: condition, kind, and the two tables the condition names.</summary>
    private static void AddJoinRows(QueryRows rows, ViewSpec? body)
    {
        var joins = body?.Joins ?? [];
        for (int i = 0; i < joins.Count; i++)
        {
            ViewJoinSpec j = joins[i];
            rows.Row(QueryAttribute.Join, order: i + 1, flag: (short)j.Kind,
                expression: j.Condition, name1: j.LeftAlias, name2: j.RightAlias);
        }
    }

    /// <summary>The single <c>0x08</c> WHERE row, when there is a WHERE.</summary>
    private static void AddWhereRow(QueryRows rows, ViewSpec? body)
    {
        if (body?.Where is { } where)
            rows.Row(QueryAttribute.Where, order: 1, expression: where);
    }

    private void AddQueryRows(int objectId, ViewSpec spec)
    {
        var rows = new QueryRows(_channel, RequireTable("MSysQueries"), objectId);

        // The row order ACE's CREATE VIEW / CREATE PROCEDURE writes (measured by whole-file diff,
        // WholeFileParityProbeTest): type, end, parameters, COLUMNS, joins, TABLES, where, group by, having,
        // order by, and the option row last — columns before tables, a derived table's included; ACE over OLE DB
        // runs such a view (DerivedTableViewAccessTests). Order fields are per-attribute counters, independent of
        // this insertion order.
        AddHeaderRows(rows, spec.Parameters);
        if (spec.Union)
        {
            // A UNION's two segments, with the operation row between them, named X7YZ_____1 and X7YZ_____2 whatever
            // the query (verified vs ACE and DAO).
            AddSourceRow(rows, spec.Tables[0] with { Alias = "X7YZ_____1" }, order: 1);
            rows.Row(QueryAttribute.Operation, order: 1, flag: (short)QueryOperation.Union);
            AddSourceRow(rows, spec.Tables[1] with { Alias = "X7YZ_____2" }, order: 2);
        }
        // A crosstab's operation row comes before its columns (verified vs ACE).
        if (spec.Crosstab is not null)
            rows.Row(QueryAttribute.Operation, order: 1, flag: (short)QueryOperation.Crosstab);
        AddColumnRows(rows, spec.Columns, spec.Crosstab);
        AddJoinRows(rows, spec);
        if (!spec.Union) AddSourceRows(rows, spec);
        AddWhereRow(rows, spec);
        AddGroupingRows(rows, spec);
        // A crosstab's PIVOT follows its ORDER BY: the field as the last GROUP BY row, then the clause as the last
        // column row, numbered past the TRANSFORM value and the headings (verified vs ACE).
        if (spec.Crosstab is { } crosstab)
        {
            rows.Row(QueryAttribute.GroupBy, order: (spec.GroupBy?.Count ?? 0) + 1, flag: CrosstabPivot, expression: crosstab.Pivot);
            rows.Row(QueryAttribute.Column, order: spec.Columns.Count + 2, flag: CrosstabPivot, expression: crosstab.PivotColumn);
        }
        AddOptionRow(rows, spec, spec.OwnerAccess);
    }

    /// <summary>A SELECT's GROUP BY, HAVING and ORDER BY rows, after its WHERE — a view's, a crosstab's, or the SELECT
    /// of an append or make-table query.</summary>
    private static void AddGroupingRows(QueryRows rows, ViewSpec? spec)
    {
        for (int i = 0; i < (spec?.GroupBy?.Count ?? 0); i++)
            rows.Row(QueryAttribute.GroupBy, order: i + 1, flag: spec!.Crosstab is null ? (short)0 : CrosstabHeading,
                expression: spec.GroupBy![i]);
        // The group filter carries no flag of its own, exactly as the WHERE row doesn't.
        if (spec?.Having is { } having)
            rows.Row(QueryAttribute.Having, order: 1, expression: having);
        for (int i = 0; i < (spec?.OrderBy?.Count ?? 0); i++)
            rows.Row(QueryAttribute.OrderBy, order: i + 1, expression: spec!.OrderBy![i].Expression,
                name1: spec.OrderBy[i].Descending ? "d" : null);
    }

    /// <summary>One stored query's rows as they are written into <c>MSysQueries</c>: the table, the query's object
    /// id, and the <c>LvExtra</c> its rows carry once a parameter with facets has been written
    /// (<see cref="AddHeaderRows"/>).</summary>
    private sealed class QueryRows(PageChannel channel, TableDefinition mq, int objectId)
    {
        /// <summary>The <c>LvExtra</c> a row carries when it has none of its own; null until a parameter with
        /// facets has been written.</summary>
        public int? CarriedLvExtra { get; set; }

        public void Row(QueryAttribute attribute, int order,
            short? flag = null, string? expression = null, string? name1 = null, string? name2 = null,
            int? lvExtra = null)
        {
            var values = new object?[mq.Columns.Count];
            Set(mq, values, "ObjectId", objectId);
            Set(mq, values, "Attribute", (byte)attribute);
            Set(mq, values, "Order", StoredQuery.PackOrder(order));
            if (flag is { } f) Set(mq, values, "Flag", f);
            if (expression is not null) Set(mq, values, "Expression", expression);
            if (name1 is not null) Set(mq, values, "Name1", name1);
            if (name2 is not null) Set(mq, values, "Name2", name2);
            // A declared parameter's length; ACE writes it here and renders the PARAMETERS clause from it.
            if ((lvExtra ?? CarriedLvExtra) is { } extra) Set(mq, values, "LvExtra", extra);
            new RowInserter(channel, mq, databaseCollation: null).Insert(values, updateIndexes: true);
        }
    }


}
