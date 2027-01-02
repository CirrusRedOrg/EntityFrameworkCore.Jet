using System;
using System.Collections.Generic;
using System.Data;

namespace EntityFrameworkCore.Jet.Data
{
    public interface ISchemaProvider
        : IDisposable
    {
        DataTable GetTables();
        IReadOnlyList<string> GetProcedureNames();
        DataTable GetColumns();
        DataTable GetIndexes();
        DataTable GetIndexColumns();
        DataTable GetRelations();
        DataTable GetRelationColumns();
        DataTable GetCheckConstraints();
    }
}