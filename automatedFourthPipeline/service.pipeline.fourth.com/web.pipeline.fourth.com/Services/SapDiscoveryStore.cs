using System;
using System.Collections.Generic;
using System.Data;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using web.pipeline.fourth.com.Models;

namespace web.pipeline.fourth.com.Services;

public sealed class SapDiscoveryStore(IConfiguration configuration)
{
    static SapDiscovery Read(string json)
    {
        var document = JsonSerializer.Deserialize<SapDiscovery>(json);
        SapDiscoverySchema.UpgradeLegacyAnswers(document);
        return document;
    }

    // Dedicated tables in the existing SQL database; the deployment script provisions them.
    async Task<SqlConnection> Open()
    {
        var connection = new SqlConnection(configuration.GetConnectionString("FourthSalesPipelineContext"));
        await connection.OpenAsync();
        return connection;
    }
    public async Task<bool> Create(SapDiscovery document, string hash, string accessCode)
    {
        await using var connection = await Open();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO SapDiscoveryDocuments(Id,AccessHash,Revision,DocumentJson,UpdatedUtc) VALUES (@id,@hash,0,@json,SYSUTCDATETIME())";
        command.Parameters.AddWithValue("@id", document.Id);
        command.Parameters.AddWithValue("@hash", hash);
        command.Parameters.AddWithValue("@json", JsonSerializer.Serialize(document));
        await command.ExecuteNonQueryAsync();
        command.CommandText = "UPDATE SapAccessCodes WITH (UPDLOCK, ROWLOCK) SET RedeemedUtc=SYSUTCDATETIME(), DiscoveryId=@id WHERE Code=@code AND RedeemedUtc IS NULL";
        command.Parameters.AddWithValue("@code", SapAccessCodeRules.Normalize(accessCode));
        if (await command.ExecuteNonQueryAsync() != 1)
        {
            await transaction.RollbackAsync();
            return false;
        }
        await transaction.CommitAsync();
        return true;
    }
    public async Task CreateDemo(SapDiscovery document, string hash)
    {
        await using var connection = await Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO SapDiscoveryDocuments(Id,AccessHash,Revision,DocumentJson,UpdatedUtc) VALUES (@id,@hash,0,@json,SYSUTCDATETIME())";
        command.Parameters.AddWithValue("@id", document.Id);
        command.Parameters.AddWithValue("@hash", hash);
        command.Parameters.AddWithValue("@json", JsonSerializer.Serialize(document));
        await command.ExecuteNonQueryAsync();
    }
    public async Task<string> GenerateAccessCode(string createdBy, string note)
    {
        await using var connection = await Open();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var code = SapAccessCodeRules.Generate();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO SapAccessCodes(Code,Note,CreatedBy,CreatedUtc) VALUES(@code,@note,@createdBy,SYSUTCDATETIME())";
            command.Parameters.AddWithValue("@code", code);
            command.Parameters.AddWithValue("@note", string.IsNullOrWhiteSpace(note) ? DBNull.Value : note.Trim());
            command.Parameters.AddWithValue("@createdBy", string.IsNullOrWhiteSpace(createdBy) ? "Administrator" : createdBy.Trim());
            try
            {
                await command.ExecuteNonQueryAsync();
                return code;
            }
            catch (SqlException error) when (error.Number is 2601 or 2627) { }
        }
        throw new InvalidOperationException("Could not generate a unique SAP access code.");
    }
    public async Task<List<SapAccessCode>> ListAccessCodes()
    {
        await using var connection = await Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT TOP (250) Code, Note, CreatedBy, CreatedUtc, RedeemedUtc, DiscoveryId FROM SapAccessCodes ORDER BY CreatedUtc DESC";
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<SapAccessCode>();
        while (await reader.ReadAsync())
            result.Add(new SapAccessCode(reader.GetString(0), reader.IsDBNull(1) ? "" : reader.GetString(1), reader.GetString(2),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)),
                reader.IsDBNull(4) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)),
                reader.IsDBNull(5) ? "" : reader.GetString(5)));
        return result;
    }
    public async Task<(SapDiscovery Document, string Hash)> Get(string id)
    {
        await using var connection = await Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DocumentJson, AccessHash FROM SapDiscoveryDocuments WHERE Id=@id";
        command.Parameters.AddWithValue("@id", id ?? "");
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? (Read(reader.GetString(0)), reader.GetString(1)) : (null, null);
    }
    public async Task<bool> Save(SapDiscovery document, int expectedRevision, string actor)
    {
        await using var connection = await Open();
        using var transaction = connection.BeginTransaction();
        document.Revision = expectedRevision + 1;
        document.UpdatedUtc = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(document);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE SapDiscoveryDocuments SET DocumentJson=@json, Revision=@new, UpdatedUtc=SYSUTCDATETIME() WHERE Id=@id AND Revision=@old";
        command.Parameters.AddWithValue("@json", json);
        command.Parameters.AddWithValue("@id", document.Id);
        command.Parameters.AddWithValue("@old", expectedRevision);
        command.Parameters.AddWithValue("@new", document.Revision);
        if (await command.ExecuteNonQueryAsync() != 1) { transaction.Rollback(); return false; }
        command.CommandText = "INSERT INTO SapDiscoveryRevisions(DocumentId,Revision,Actor,Status,ChangedUtc,DocumentJson) VALUES(@id,@new,@actor,@status,SYSUTCDATETIME(),@json)";
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@status", document.Status);
        await command.ExecuteNonQueryAsync();
        transaction.Commit();
        return true;
    }
    public async Task<List<SapDiscovery>> List()
    {
        await using var connection = await Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT TOP (250) DocumentJson FROM SapDiscoveryDocuments ORDER BY UpdatedUtc DESC";
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<SapDiscovery>();
        while (await reader.ReadAsync()) result.Add(Read(reader.GetString(0)));
        return result;
    }
    public async Task<List<SapRevision>> History(string id)
    {
        await using var connection = await Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Revision, Actor, Status, ChangedUtc, DocumentJson FROM SapDiscoveryRevisions WHERE DocumentId=@id ORDER BY Revision DESC";
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<SapRevision>();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)), reader.GetString(4)));
        return result;
    }
}
