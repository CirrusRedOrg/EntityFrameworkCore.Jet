// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.OleDb;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EntityFrameworkCore.Jet.Data;
using EntityFrameworkCore.Jet.Infrastructure.Internal;
using Microsoft.CodeAnalysis.Differencing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;

#pragma warning disable IDE0022 // Use block body for methods
// ReSharper disable SuggestBaseTypeForParameter
namespace EntityFrameworkCore.Jet.FunctionalTests.TestUtilities
{
    public class JetTestStore : RelationalTestStore
    {
        public const int CommandTimeout = 300;

        private static string CurrentDirectory
            => Environment.CurrentDirectory;

        public static async Task<JetTestStore> GetNorthwindStoreAsync()
            => (JetTestStore)await JetNorthwindTestStoreFactory.Instance
                .GetOrCreate(JetNorthwindTestStoreFactory.Name).InitializeAsync(null, (Func<DbContext>?)null);

        public static JetTestStore GetOrCreate(string name)
            => new(name);

        public static async Task<JetTestStore> GetOrCreateInitializedAsync(string name)
            => await new JetTestStore(name).InitializeJetAsync(null, (Func<DbContext>?)null, null);

        public static JetTestStore GetOrCreateWithInitScript(string name, string initScript)
            => new(name, initScript: initScript);

        public static JetTestStore GetOrCreateWithScriptPath(
            string name,
            string scriptPath,
            bool shared = true)
            => new(name, scriptPath: scriptPath, shared: shared);

        public static JetTestStore Create(string name)
            => new(name, shared: false);

        public static async Task<JetTestStore> CreateInitializedAsync(
            string name,
            bool? multipleActiveResultSets = null)
            => await new JetTestStore(name, shared: false)
                .InitializeJetAsync(null, (Func<DbContext>?)null, null);

        private readonly string? _initScript;
        private readonly string? _scriptPath;

        private JetTestStore(
            string name,
            string? initScript = null,
            string? scriptPath = null,
            bool shared = true)
            : base(name + ".accdb", shared, CreateConnection(name))
        {
            if (initScript != null)
            {
                _initScript = initScript;
            }

            if (scriptPath != null)
            {
                _scriptPath = Path.Combine(Path.GetDirectoryName(typeof(JetTestStore).Assembly.Location)!, scriptPath);
            }
        }

        public async Task<JetTestStore> InitializeJetAsync(
            IServiceProvider? serviceProvider,
            Func<DbContext>? createContext,
            Func<DbContext, Task>? seed)
            => (JetTestStore)await InitializeAsync(serviceProvider, createContext, seed);

        public async Task<JetTestStore> InitializeJetAsync(
            IServiceProvider serviceProvider,
            Func<JetTestStore, DbContext> createContext,
            Func<DbContext, Task> seed)
            => await InitializeJetAsync(serviceProvider, () => createContext(this), seed);

        protected override async Task InitializeAsync(Func<DbContext> createContext, Func<DbContext, Task>? seed, Func<DbContext, Task>? clean)
        {
            if (!await CleanDatabaseAsync(clean))
            {
                return;
            }

            if (_scriptPath != null)
            {
                ExecuteScript(await File.ReadAllTextAsync(_scriptPath));
            }
            else
            {
                using var context = createContext();
                await context.Database.EnsureCreatedResilientlyAsync();

                if (_initScript != null)
                {
                    ExecuteScript(_initScript);
                }

                if (seed != null)
                {
                    await seed(context);
                }
            }
        }

        public override DbContextOptionsBuilder AddProviderOptions(DbContextOptionsBuilder builder)
            // Match EF Core's own SqlServer/Sqlite test stores, which do NOT enable sensitive-data logging at the
            // store level (individual fixtures opt in where they need it). The blanket setting made the captured
            // command logs balloon into large sensitive strings that pile up in the 32-bit test host.
            => UseConnectionString
                ? builder.UseJet(ConnectionString, b => b.ApplyConfiguration().UseShortTextForSystemString())
                : builder.UseJet(Connection, b => b.ApplyConfiguration().UseShortTextForSystemString());

        // As EF's SqlServerTestStore: an existing database is cleaned, never deleted. Test classes that share a
        // fixture share one non-shared store file, and the other class's fixture keeps its store - and so the
        // file - open until that class finishes, so deleting it failed with "being used by another process".
        private async Task<bool> CleanDatabaseAsync(Func<DbContext, Task>? clean)
        {
            var connectionString = CreateConnectionString(Name);

            if (JetConnection.DatabaseExists(connectionString))
            {
                // Only reseed scripted databases during CI runs
                if (_scriptPath != null && !TestEnvironment.IsCI)
                {
                    //return false;
                }

                CloseStoreConnection();

                await using var context = new DbContext(
                    AddProviderOptions(new DbContextOptionsBuilder().EnableServiceProviderCaching(false)).Options);
                await CleanAsync(context);

                if (clean != null)
                {
                    await clean(context);
                }

                return true;
            }

            JetConnection.CreateDatabase(connectionString);
            //WaitForExists((JetConnection)Connection);
            return true;
        }

        public override Task CleanAsync(DbContext context, bool createTables = true)
        {
            context.Database.EnsureClean(createTables);
            return base.CleanAsync(context, createTables);
        }

        public void ExecuteScript(string script)
            => Execute(
                Connection, command =>
                {
                    foreach (var batch in
                             new Regex(@"\s*;\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromMilliseconds(1000.0))
                                 .Split(script).Where(b => !string.IsNullOrEmpty(b)))
                    {
                        command.CommandText = batch;
                        command.ExecuteNonQuery();
                    }

                    return 0;
                }, "");

        private static void WaitForExists(JetConnection connection)
            => new TestJetRetryingExecutionStrategy().Execute(connection, WaitForExistsImplementation);

        private static void WaitForExistsImplementation(JetConnection connection)
        {
            var retryCount = 0;
            while (true)
            {
                try
                {
                    if (connection.State != ConnectionState.Closed)
                    {
                        connection.Close();
                    }

                    JetConnection.ClearPool(connection);

                    connection.Open();
                    connection.Close();
                    return;
                }
                catch (Exception /*e*/)
                {
                    if (++retryCount >= 30
                        /*|| e.Number != 233 && e.Number != -2 && e.Number != 4060 && e.Number != 1832 && e.Number != 5120*/)
                    {
                        throw;
                    }

                    Thread.Sleep(100);
                }
            }
        }

        public void DeleteDatabase()
        {
            CloseStoreConnection();
            JetConnection.DropDatabase(CreateConnectionString(Name));
        }

        // A connection sees another connection's schema changes only after ACE's PageTimeout (5 s): measured, a
        // connection opened before another one recreated a table and its index still failed DROP INDEX on it 2 s
        // later ("Cannot find table or constraint") and succeeded after 5 s, while one opened after the change
        // succeeded at once. The store's connection outlives the tests that recreate the file's tables, so it is
        // closed before the file is cleaned or deleted, and whatever opens next reads the catalog as it now is.
        private void CloseStoreConnection()
        {
            if (ConnectionState != ConnectionState.Closed)
            {
                CloseConnection();
            }
        }

        public override void OpenConnection()
            => new TestJetRetryingExecutionStrategy().Execute(Connection, connection => connection.Open());

        public override Task OpenConnectionAsync()
            => new TestJetRetryingExecutionStrategy().ExecuteAsync(Connection, connection => connection.OpenAsync());

        public T ExecuteScalar<T>(string sql, params object[] parameters)
            => ExecuteScalar<T>(Connection, sql, parameters);

        private static T ExecuteScalar<T>(DbConnection connection, string sql, params object[] parameters)
            => Execute(connection, command => (T)command.ExecuteScalar()!, sql, false, parameters);

        public Task<T> ExecuteScalarAsync<T>(string sql, params object[] parameters)
            => ExecuteScalarAsync<T>(Connection, sql, parameters);

        private static Task<T> ExecuteScalarAsync<T>(DbConnection connection, string sql, IReadOnlyList<object>? parameters = null)
            => ExecuteAsync(connection, async command => (T)(await command.ExecuteScalarAsync())!, sql, false, parameters);

        public int ExecuteNonQuery(string sql, params object[] parameters)
            => ExecuteNonQuery(Connection, sql, parameters);

        private static int ExecuteNonQuery(DbConnection connection, string sql, object[]? parameters = null)
            => Execute(connection, command => command.ExecuteNonQuery(), sql, false, parameters);

        public Task<int> ExecuteNonQueryAsync(string sql, params object[] parameters)
            => ExecuteNonQueryAsync(Connection, sql, parameters);

        private static Task<int> ExecuteNonQueryAsync(DbConnection connection, string sql, IReadOnlyList<object>? parameters = null)
            => ExecuteAsync(connection, command => command.ExecuteNonQueryAsync(), sql, false, parameters);

        public IEnumerable<T> Query<T>(string sql, params object[] parameters)
            => Query<T>(Connection, sql, parameters);

        private static IEnumerable<T> Query<T>(DbConnection connection, string sql, object[]? parameters = null)
            => Execute(
                connection, command =>
                {
                    using var dataReader = command.ExecuteReader();
                    var results = Enumerable.Empty<T>();
                    while (dataReader.Read())
                    {
                        results = results.Concat([dataReader.GetFieldValue<T>(0)]);
                    }

                    return results;
                }, sql, false, parameters);

        public Task<IEnumerable<T>> QueryAsync<T>(string sql, params object[] parameters)
            => QueryAsync<T>(Connection, sql, parameters);

        private static Task<IEnumerable<T>> QueryAsync<T>(DbConnection connection, string sql, object[]? parameters = null)
            => ExecuteAsync(
                connection, async command =>
                {
                    using var dataReader = await command.ExecuteReaderAsync();
                    var results = Enumerable.Empty<T>();
                    while (await dataReader.ReadAsync())
                    {
                        results = results.Concat([await dataReader.GetFieldValueAsync<T>(0)]);
                    }

                    return results;
                }, sql, false, parameters);

        private static T Execute<T>(
            DbConnection connection, Func<DbCommand, T> execute, string sql,
            bool useTransaction = false, object[]? parameters = null)
            => new TestJetRetryingExecutionStrategy().Execute(
                new
                {
                    connection,
                    execute,
                    sql,
                    useTransaction,
                    parameters
                },
                state => ExecuteCommand(state.connection, state.execute, state.sql, state.useTransaction, state.parameters));

        private static T ExecuteCommand<T>(
            DbConnection connection, Func<DbCommand, T> execute, string sql, bool useTransaction, object[]? parameters)
        {
            if (connection.State != ConnectionState.Closed)
            {
                connection.Close();
            }

            connection.Open();
            try
            {
                using var transaction = useTransaction ? connection.BeginTransaction() : null;
                T result;
                using (var command = CreateCommand(connection, sql, parameters))
                {
                    command.Transaction = transaction;
                    result = execute(command);
                }

                transaction?.Commit();

                return result;
            }
            finally
            {
                if (connection.State != ConnectionState.Closed)
                {
                    connection.Close();
                }
            }
        }

        private static Task<T> ExecuteAsync<T>(
            DbConnection connection, Func<DbCommand, Task<T>> executeAsync, string sql,
            bool useTransaction = false, IReadOnlyList<object>? parameters = null)
            => new TestJetRetryingExecutionStrategy().ExecuteAsync(
                new
                {
                    connection,
                    executeAsync,
                    sql,
                    useTransaction,
                    parameters
                },
                state => ExecuteCommandAsync(state.connection, state.executeAsync, state.sql, state.useTransaction, state.parameters));

        private static async Task<T> ExecuteCommandAsync<T>(
            DbConnection connection, Func<DbCommand, Task<T>> executeAsync, string sql, bool useTransaction,
            IReadOnlyList<object>? parameters)
        {
            if (connection.State != ConnectionState.Closed)
            {
                await connection.CloseAsync();
            }

            await connection.OpenAsync();
            try
            {
                using var transaction = useTransaction ? await connection.BeginTransactionAsync() : null;
                T result;
                using (var command = CreateCommand(connection, sql, parameters))
                {
                    result = await executeAsync(command);
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync();
                }

                return result;
            }
            finally
            {
                if (connection.State != ConnectionState.Closed)
                {
                    await connection.CloseAsync();
                }
            }
        }

        private static DbCommand CreateCommand(
            DbConnection connection, string commandText, IReadOnlyList<object>? parameters = null)
        {
            var command = (JetCommand)connection.CreateCommand();

            command.CommandText = commandText;
            command.CommandTimeout = CommandTimeout;

            if (parameters != null)
            {
                for (var i = 0; i < parameters.Count; i++)
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "p" + i;
                    parameter.Value = parameters[i];

                    command.Parameters.Add(parameter);
                }
            }

            return command;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();

            // Clean up the database using a local file, as it might get deleted later

            // Keep local file for debugging purposes.
            // DeleteDatabase();
        }

        private static JetConnection CreateConnection(string name)
        {
            var connectionString = CreateConnectionString(name);
            return new JetConnection(connectionString);
        }

        public static string CreateConnectionString(string name)
        {
            var defaultConnectionString = TestEnvironment.DefaultConnection;
            var dataAccessProviderFactory = JetFactory.GetDataAccessProviderFactory(JetConnection.GetDataAccessProviderType(defaultConnectionString));
            var connectionStringBuilder = dataAccessProviderFactory.CreateConnectionStringBuilder();

            connectionStringBuilder!.ConnectionString = defaultConnectionString;
            connectionStringBuilder.SetDataSource(name);

            return connectionStringBuilder.ToString();
        }

        public override string NormalizeDelimitersInRawString(string sql)
            => sql.Replace("[", "`").Replace("]", "`");

        public bool IsOleDb()
        {
            return ((EntityFrameworkCore.Jet.Data.JetConnection)Connection).DataAccessProviderFactory is OleDbFactory;
        }
    }
}