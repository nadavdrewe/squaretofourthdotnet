using System;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    internal static class SquareSqlTransactionLock
    {
        public static async Task AcquireAsync(FourthPipelineContext db, IDbContextTransaction transaction,
            string resourceName, CancellationToken ct)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = """
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 10000, @DbPrincipal = 'public';
                SELECT @result;
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@resource";
            parameter.Value = resourceName;
            command.Parameters.Add(parameter);
            if (await command.ExecuteScalarAsync(ct) is not int result || result < 0)
                throw new InvalidOperationException("Could not acquire the Square connection lock. Retry the connection.");
        }
    }
}
