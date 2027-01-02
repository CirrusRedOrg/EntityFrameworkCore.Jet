// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Text;
using EntityFrameworkCore.Jet.Data;
using EntityFrameworkCore.Jet.Design.Internal;
using Microsoft.EntityFrameworkCore.Internal;
using Microsoft.EntityFrameworkCore.Scaffolding;
using EntityFrameworkCore.Jet.Diagnostics.Internal;
using EntityFrameworkCore.Jet.Scaffolding.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Scaffolding.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace EntityFrameworkCore.Jet.FunctionalTests.TestUtilities
{
    public class JetDatabaseCleaner : RelationalDatabaseCleaner
    {
        private List<string> _procedures = [];

        protected override IDatabaseModelFactory CreateDatabaseModelFactory(ILoggerFactory loggerFactory)
        {
            var services = new ServiceCollection();
            services.AddEntityFrameworkJet();

            new JetDesignTimeServices().ConfigureDesignTimeServices(services);

            return services
                .BuildServiceProvider() // No scope validation; cleaner violates scopes, but only resolve services once.
                .GetRequiredService<IDatabaseModelFactory>();
        }

        protected override bool AcceptTable(DatabaseTable table)
            => table is not DatabaseView;

        // A script's stored queries are dropped by name ahead of the tables: its views as SqliteDatabaseCleaner drops
        // them, its procedures as SqlServerDatabaseCleaner drops them. The database model carries no procedures, so
        // they are read from the connection's schema provider first. A database that does not exist has none, and the
        // base creates it.
        public override void Clean(DatabaseFacade facade, bool createTables = true)
        {
            if (facade.GetService<IRelationalDatabaseCreator>().Exists())
            {
                var connection = (JetConnection)facade.GetDbConnection();

                var opened = false;
                if (connection.State != ConnectionState.Open)
                {
                    connection.Open();
                    opened = true;
                }

                try
                {
                    using var schemaProvider = SchemaProvider.CreateInstance(connection.SchemaProviderType, connection);
                    _procedures = schemaProvider.GetProcedureNames().ToList();
                }
                finally
                {
                    if (opened)
                    {
                        connection.Close();
                    }
                }
            }

            base.Clean(facade, createTables);
        }

        protected override string BuildCustomSql(DatabaseModel databaseModel)
        {
            var views = databaseModel.Tables.OfType<DatabaseView>().Select(view => view.Name).ToList();

            var sql = new StringBuilder();
            foreach (var view in views)
            {
                sql.AppendLine($"DROP VIEW `{view}`").AppendLine("GO");
            }

            foreach (var procedure in _procedures)
            {
                sql.AppendLine($"DROP PROCEDURE `{procedure}`").AppendLine("GO");
            }

            return sql.ToString();
        }
    }
}
