using DuckDB.NET.Data.Connection;
using DuckDB.NET.Data.Profiling.Statistics;

namespace DuckDB.NET.Data.PreparedStatement;

internal sealed class PreparedStatement : IDisposable
{
    private readonly DuckDBPreparedStatement statement;
    private StatementProfiler? statementProfiler;

    private PreparedStatement(DuckDBPreparedStatement statement)
    {
        this.statement = statement;
    }

    public static IEnumerable<StatementResult> PrepareMultiple(DuckDBNativeConnection connection, string query, DuckDBParameterCollection parameters, bool useStreamingMode, Action<DuckDBStatementType>? statementValidator = null)
    {
        var statementCount = NativeMethods.ExtractStatements.DuckDBExtractStatements(connection, query, out var extractedStatements);

        using (extractedStatements)
        {
            _ = ConnectionStatistics.TryGetFor(connection, out var stats);
            // One query profiler for the whole batch: it tracks the execution of all its statements.
            var queryProfiler = stats?.CreateQueryProfiler((int)statementCount);
            queryProfiler?.StartTimer();

            if (statementCount == 0)
            {
                var error = NativeMethods.ExtractStatements.DuckDBExtractStatementsError(extractedStatements);

                queryProfiler?.SetState(DuckDBState.Error, DuckDBErrorType.Parser, error);
                queryProfiler?.StopTimer();

                throw new DuckDBException(error);
            }

            try
            {
                for (ulong index = 0; index < statementCount; index++)
                {
                    var status = NativeMethods.ExtractStatements.DuckDBPrepareExtractedStatement(connection, extractedStatements, (long)index, out var statement);

                    var statementProfiler = queryProfiler?.CreateStatementProfiler((int)index);

                    if (status.IsSuccess())
                    {
                        using var preparedStatement = new PreparedStatement(statement);
                        preparedStatement.statementProfiler = statementProfiler;
                        var statementType = NativeMethods.PreparedStatements.DuckDBPreparedStatementType(statement);

                        // Runs after this statement is prepared and before it is executed, so the validator sees the
                        // effects of the previous statements of the batch (e.g. a table they created).
                        statementValidator?.Invoke(statementType);

                        var result = preparedStatement.Execute(parameters, useStreamingMode, connection);

                        // Stop the query profiler right after the last statement has been executed, so the total
                        // time of the batch does not include the retrieval of the data of the last statement.
                        if (index == statementCount - 1)
                        {
                            queryProfiler?.StopTimer();
                        }

                        yield return new StatementResult(result, statementType);
                    }
                    else
                    {
                        var exception = PrepareFailed(statement, connection);
                        statementProfiler?.SetState(status, exception.Message);
                        throw exception;
                    }
                }
            }
            finally
            {
                // Also stops the profiler when preparing or executing a statement throws.
                queryProfiler?.StopTimer();
            }
        }
    }

    /// <summary>
    /// Prepares a command that holds exactly one statement, to be executed many times. A command of several statements
    /// returns null: a later statement can depend on an earlier one having run, so each is prepared just before it runs.
    /// </summary>
    public static PreparedStatementEntry? PrepareSingle(DuckDBNativeConnection connection, string query)
    {
        var statementCount = NativeMethods.ExtractStatements.DuckDBExtractStatements(connection, query, out var extractedStatements);

        using (extractedStatements)
        {
            if (statementCount == 0)
            {
                var error = NativeMethods.ExtractStatements.DuckDBExtractStatementsError(extractedStatements);
                throw new DuckDBException(string.IsNullOrEmpty(error) ? "The command text holds no statement to prepare" : error);
            }

            if (statementCount != 1)
            {
                return null;
            }

            var status = NativeMethods.ExtractStatements.DuckDBPrepareExtractedStatement(connection, extractedStatements, 0, out var statement);

            if (!status.IsSuccess())
            {
                using (statement)
                {
                    throw PrepareFailed(statement, connection);
                }
            }

            try
            {
                return new PreparedStatementEntry(statement);
            }
            catch
            {
                statement.Dispose();
                throw;
            }
        }
    }

    private static DuckDBException PrepareFailed(DuckDBPreparedStatement statement, DuckDBNativeConnection connection)
    {
        var errorMessage = NativeMethods.PreparedStatements.DuckDBPrepareError(statement);

        if (string.IsNullOrEmpty(errorMessage))
        {
            errorMessage = "DuckDBQuery failed";
        }

        return new DuckDBException(errorMessage, UdfExceptionStore.Retrieve(connection));
    }

    private DuckDBResult Execute(DuckDBParameterCollection parameterCollection, bool useStreamingMode, DuckDBNativeConnection connection)
    {
        var profiler = statementProfiler;
        profiler?.StartTimer();

        try
        {
            BindParameters(statement, parameterCollection, null);

            return Execute(statement, useStreamingMode, connection, profiler);
        }
        finally
        {
            profiler?.StopTimer();
        }
    }

    internal static DuckDBResult Execute(DuckDBPreparedStatement statement, bool useStreamingMode, DuckDBNativeConnection connection, StatementProfiler? profiler = null)
    {
        var status = useStreamingMode
            ? NativeMethods.PreparedStatements.DuckDBExecutePreparedStreaming(statement, out var queryResult)
            : NativeMethods.PreparedStatements.DuckDBExecutePrepared(statement, out queryResult);

        if (!status.IsSuccess())
        {
            var errorMessage = NativeMethods.Query.DuckDBResultError(ref queryResult);
            var errorType = NativeMethods.Query.DuckDBResultErrorType(ref queryResult);

            profiler?.SetState(status, errorType, string.IsNullOrEmpty(errorMessage) ? "DuckDB execution failed" : errorMessage);

            try
            {
                queryResult.ThrowOnError(connection, "DuckDB execution failed");
            }
            finally
            {
                queryResult.Close();
            }
        }

        profiler?.AcquireMetrics();

        return queryResult;
    }

    /// <summary>
    /// Binds the parameters of the collection to the statement. With an entry, the parameter count, the type of each
    /// parameter and the index of each name come from what the entry read when it was prepared; without one, they
    /// are asked of DuckDB.
    /// </summary>
    internal static void BindParameters(DuckDBPreparedStatement preparedStatement, DuckDBParameterCollection parameterCollection, PreparedStatementEntry? entry)
    {
        var expectedParameters = entry?.ParameterCount ?? NativeMethods.PreparedStatements.DuckDBParams(preparedStatement);
        if (parameterCollection.Count < expectedParameters)
        {
            throw new InvalidOperationException($"Invalid number of parameters. Expected {expectedParameters}, got {parameterCollection.Count}");
        }

        // Index-based iteration over the typed collection avoids the per-execution allocations of
        // OfType<>().Any(...) and of the boxed List enumerator that `foreach (DuckDBParameter ...)`
        // over the non-generic collection would produce. BindParameters runs on every execution.
        var count = parameterCollection.Count;

        var hasNamedParameters = false;
        for (var i = 0; i < count; i++)
        {
            if (!string.IsNullOrEmpty(parameterCollection[i].ParameterName))
            {
                hasNamedParameters = true;
                break;
            }
        }

        if (hasNamedParameters)
        {
            for (var i = 0; i < count; i++)
            {
                var param = parameterCollection[i];
                if (TryGetParameterIndex(preparedStatement, param.ParameterName, entry, out var index))
                {
                    BindParameter(preparedStatement, index, param, entry);
                }
            }
        }
        else
        {
            for (var i = 0; i < expectedParameters; ++i)
            {
                var param = parameterCollection[i];
                BindParameter(preparedStatement, i + 1, param, entry);
            }
        }
    }

    private static bool TryGetParameterIndex(DuckDBPreparedStatement preparedStatement, string name, PreparedStatementEntry? entry, out long index)
    {
        if (entry is not null)
        {
            return entry.TryGetParameterIndex(name, out index);
        }

        var found = NativeMethods.PreparedStatements.DuckDBBindParameterIndex(preparedStatement, out var nativeIndex, name).IsSuccess();
        index = nativeIndex;
        return found;
    }

    private static void BindParameter(DuckDBPreparedStatement preparedStatement, long index, DuckDBParameter parameter, PreparedStatementEntry? entry)
    {
        if (entry is not null)
        {
            var (logicalType, duckDBType) = entry.GetParameterType(index);
            BindValue(preparedStatement, index, parameter, logicalType, duckDBType);
            return;
        }

        using var parameterLogicalType = NativeMethods.PreparedStatements.DuckDBParamLogicalType(preparedStatement, index);
        BindValue(preparedStatement, index, parameter, parameterLogicalType, NativeMethods.LogicalType.DuckDBGetTypeId(parameterLogicalType));
    }

    private static void BindValue(DuckDBPreparedStatement preparedStatement, long index, DuckDBParameter parameter, DuckDBLogicalType logicalType, DuckDBType duckDBType)
    {
        using var duckDBValue = parameter.Value.ToDuckDBValue(logicalType, duckDBType, parameter.AssignedDbType, new ParameterLabel(index, parameter.ParameterName));

        var result = NativeMethods.PreparedStatements.DuckDBBindValue(preparedStatement, index, duckDBValue);

        if (!result.IsSuccess())
        {
            var errorMessage = NativeMethods.PreparedStatements.DuckDBPrepareError(preparedStatement);
            throw new InvalidOperationException($"Unable to bind parameter {index}: {errorMessage}");
        }
    }

    public void Dispose()
    {
        statement.Dispose();
    }
}