using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Lernumi.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Lernumi.Api.Infrastructure;

public sealed class Row : Dictionary<string, object?>
{
    public string? Str(string key) => TryGetValue(key, out var value) && value is not null
        ? Convert.ToString(value, CultureInfo.InvariantCulture)
        : null;

    public Guid Id(string key = "id") => Get<Guid>(key);
    public Guid? GuidOrNull(string key) => Get<Guid?>(key);
    public T Get<T>(string key) => Db.ConvertValue<T>(TryGetValue(key, out var value) ? value : null)!;
}

public sealed class Db(LernumiDbContext context)
{
    public LernumiDbContext Context { get; } = context;

    public static string ContainsPattern(string value)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        return $"%{escaped}%";
    }

    public async Task Add<T>(T entity) where T : class
    {
        var entry = Context.Add(entity);
        try { await SaveChanges(); }
        finally { entry.State = EntityState.Detached; }
    }

    public async Task SaveChanges()
    {
        try { await Context.SaveChangesAsync(); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException postgres)
        {
            ExceptionDispatchInfo.Capture(postgres).Throw();
        }
    }

    public Task<List<Row>> Query(string sql, object? args = null) => Run(sql, args, async command =>
    {
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Row();
            for (var index = 0; index < reader.FieldCount; index++)
                row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            rows.Add(row);
        }
        return rows;
    });

    public async Task<Row?> One(string sql, object? args = null) => (await Query(sql, args)).FirstOrDefault();

    public Task<T?> Scalar<T>(string sql, object? args = null) =>
        Run(sql, args, async command => ConvertValue<T>(await command.ExecuteScalarAsync()));

    public Task<int> Execute(string sql, object? args = null) => Run(sql, args, command => command.ExecuteNonQueryAsync());

    public async Task<T> Transaction<T>(Func<Task<T>> operation)
    {
        if (Context.Database.CurrentTransaction is not null)
            return await operation();

        await using var transaction = await Context.Database.BeginTransactionAsync();
        var result = await operation();
        await transaction.CommitAsync();
        return result;
    }

    public Task Transaction(Func<Task> operation) => Transaction(async () =>
    {
        await operation();
        return true;
    });

    // PostgreSQL-specific statements use the EF connection and its current transaction.
    private async Task<T> Run<T>(string sql, object? args, Func<DbCommand, Task<T>> operation)
    {
        var database = Context.Database;
        await database.OpenConnectionAsync();
        try
        {
            await using var command = database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            command.Transaction = database.CurrentTransaction?.GetDbTransaction();
            if (database.GetCommandTimeout() is { } timeout)
                command.CommandTimeout = timeout;
            foreach (var (key, value) in Parameters(args))
            {
                var parameter = new NpgsqlParameter(key, value ?? DBNull.Value);
                if (value is null)
                    parameter.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Unknown;
                command.Parameters.Add(parameter);
            }
            return await operation(command);
        }
        finally
        {
            await database.CloseConnectionAsync();
        }
    }

    private static Dictionary<string, object?> Parameters(object? args) => args switch
    {
        null => [],
        IEnumerable<KeyValuePair<string, object?>> items => items.ToDictionary(),
        IDictionary dictionary => dictionary.Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => entry.Value),
        _ => args.GetType().GetProperties().ToDictionary(property => property.Name, property => property.GetValue(args))
    };

    internal static T? ConvertValue<T>(object? value)
    {
        if (value is null or DBNull)
            return default;
        if (value is T typed)
            return typed;

        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (target == typeof(Guid) && value is string guid)
            return (T)(object)Guid.Parse(guid);
        if (target == typeof(DateTimeOffset) && value is DateTime date)
            return (T)(object)new DateTimeOffset(date);
        if (target == typeof(DateOnly) && value is DateTime dateOnly)
            return (T)(object)DateOnly.FromDateTime(dateOnly);
        return (T)Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }
}
