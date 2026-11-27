using System.Globalization;
using Npgsql;

namespace Rag.Storage;

/// <summary>A chunk's position, text and embedding within a source document.</summary>
public sealed record RagChunk(int Ordinal, string Text, float[] Embedding);

/// <summary>A retrieved source chunk and its cosine distance and similarity.</summary>
public sealed record RagMatch(string SourceId, int Ordinal, string Text, double Distance, double Similarity);

/// <summary>Local PostgreSQL storage for a single embedding model and dimension.</summary>
public sealed class RagStore
{
    private readonly string _connectionString;
    private readonly string _model;
    private readonly int _dimensions;

    /// <summary>Creates a store. Initialization must be called before reading or writing.</summary>
    public RagStore(string connectionString, string model, int dimensions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (dimensions is < 1 or > 16000)
            throw new ArgumentOutOfRangeException(nameof(dimensions));

        _connectionString = connectionString;
        _model = model;
        _dimensions = dimensions;
    }

    /// <summary>Creates the extension and empty-store schema, or verifies its model identity.</summary>
    /// <exception cref="InvalidOperationException">The existing store uses a different model or dimension.</exception>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        const string schema = """
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE IF NOT EXISTS rag_store_settings (
                singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                model text NOT NULL,
                dimensions integer NOT NULL CHECK (dimensions BETWEEN 1 AND 16000),
                UNIQUE (singleton, model, dimensions)
            );
            CREATE TABLE IF NOT EXISTS rag_chunks (
                source_id text NOT NULL,
                ordinal integer NOT NULL CHECK (ordinal >= 0),
                content text NOT NULL,
                embedding vector NOT NULL,
                singleton boolean NOT NULL DEFAULT true CHECK (singleton),
                model text NOT NULL,
                dimensions integer NOT NULL,
                PRIMARY KEY (source_id, ordinal),
                FOREIGN KEY (singleton, model, dimensions)
                    REFERENCES rag_store_settings (singleton, model, dimensions),
                CHECK (vector_dims(embedding) = dimensions)
            );
            INSERT INTO rag_store_settings (singleton, model, dimensions)
            VALUES (true, @model, @dimensions)
            ON CONFLICT (singleton) DO NOTHING;
            """;
        await using (var command = new NpgsqlCommand(schema, connection, transaction))
        {
            command.Parameters.AddWithValue("model", _model);
            command.Parameters.AddWithValue("dimensions", _dimensions);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await VerifySettingsAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Atomically replaces all chunks for one source. The chunk list must be nonempty and ordered from zero.</summary>
    /// <exception cref="InvalidOperationException">The store's model identity differs.</exception>
    public async Task ReplaceDocumentAsync(
        string sourceId, IReadOnlyList<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(chunks);
        if (chunks.Count == 0)
            throw new ArgumentException("At least one chunk is required.", nameof(chunks));

        var prepared = new (int Ordinal, string Text, string Vector)[chunks.Count];
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i] ?? throw new ArgumentException("Chunks cannot contain null.", nameof(chunks));
            if (chunk.Ordinal != i)
                throw new ArgumentException("Chunk ordinals must be consecutive and start at zero.", nameof(chunks));
            ArgumentException.ThrowIfNullOrWhiteSpace(chunk.Text);
            prepared[i] = (chunk.Ordinal, chunk.Text, FormatVector(chunk.Embedding));
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await VerifySettingsAsync(connection, transaction, cancellationToken);

        // A transaction-scoped lock also serializes concurrent replacements of a previously absent document.
        await using (var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@source, 0));", connection, transaction))
        {
            command.Parameters.AddWithValue("source", sourceId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var command = new NpgsqlCommand(
            "DELETE FROM rag_chunks WHERE source_id = @source;", connection, transaction))
        {
            command.Parameters.AddWithValue("source", sourceId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        const string insert = """
            INSERT INTO rag_chunks (source_id, ordinal, content, embedding, model, dimensions)
            VALUES (@source, @ordinal, @content, CAST(@embedding AS vector), @model, @dimensions);
            """;
        foreach (var chunk in prepared)
        {
            await using var command = new NpgsqlCommand(insert, connection, transaction);
            command.Parameters.AddWithValue("source", sourceId);
            command.Parameters.AddWithValue("ordinal", chunk.Ordinal);
            command.Parameters.AddWithValue("content", chunk.Text);
            command.Parameters.AddWithValue("embedding", chunk.Vector);
            command.Parameters.AddWithValue("model", _model);
            command.Parameters.AddWithValue("dimensions", _dimensions);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Returns up to <paramref name="limit"/> chunks in ascending cosine distance order.</summary>
    /// <exception cref="InvalidOperationException">The store's model identity differs.</exception>
    public async Task<IReadOnlyList<RagMatch>> SearchAsync(
        float[] embedding, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var vector = FormatVector(embedding);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await VerifySettingsAsync(connection, transaction, cancellationToken);
        const string sql = """
            SELECT source_id, ordinal, content, embedding <=> CAST(@embedding AS vector) AS distance
            FROM rag_chunks
            ORDER BY distance, source_id COLLATE "C", ordinal
            LIMIT @limit;
            """;
        var matches = new List<RagMatch>();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("embedding", vector);
            command.Parameters.AddWithValue("limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var distance = reader.GetDouble(3);
                matches.Add(new RagMatch(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                    distance, 1 - distance));
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return matches;
    }

    private async Task VerifySettingsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT model, dimensions FROM rag_store_settings WHERE singleton = true FOR SHARE;",
            connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The store has not been initialized.");
        if (!string.Equals(reader.GetString(0), _model, StringComparison.Ordinal) || reader.GetInt32(1) != _dimensions)
            throw new InvalidOperationException("The embedding model or dimensions do not match the initialized store.");
    }

    private string FormatVector(float[] embedding)
    {
        ArgumentNullException.ThrowIfNull(embedding);
        if (embedding.Length != _dimensions)
            throw new ArgumentException("Embedding dimensions do not match the store.", nameof(embedding));
        var values = new string[embedding.Length];
        double squaredNorm = 0;
        var maxMagnitude = 0f;
        for (var i = 0; i < embedding.Length; i++)
        {
            var value = embedding[i];
            if (!float.IsFinite(value))
                throw new ArgumentException("Embedding values must be finite.", nameof(embedding));
            squaredNorm += (double)value * value;
            maxMagnitude = Math.Max(maxMagnitude, Math.Abs(value));
            values[i] = value.ToString("R", CultureInfo.InvariantCulture);
        }
        // pgvector 0.8.7 accumulates cosine norms in float; avoid zero or overflowed norms.
        if (maxMagnitude < 1.0842022e-19f || squaredNorm > float.MaxValue / 2.0)
            throw new ArgumentException("Embedding magnitude is outside the safe cosine range.", nameof(embedding));
        return "[" + string.Join(",", values) + "]";
    }
}
