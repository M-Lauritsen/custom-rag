using System.Text;
using System.Text.Json;
using Npgsql;
using Rag.ConsoleApp;
using Rag.Storage;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    var command = Command.Parse(args);
    var password = Environment.GetEnvironmentVariable("RAG_POSTGRES_PASSWORD");
    if (string.IsNullOrWhiteSpace(password))
        throw new UserError("Set RAG_POSTGRES_PASSWORD in the process environment.");

    var connection = new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1",
        Port = 15432,
        Database = "rag",
        Username = "rag",
        Password = password
    };
    var store = new RagStore(connection.ConnectionString, OllamaClient.EmbeddingModel, OllamaClient.Dimensions);
    using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:11435"), Timeout = TimeSpan.FromMinutes(10) };
    var ollama = new OllamaClient(http);

    if (command.Name == "ingest")
    {
        var sourceFiles = InputFiles.Resolve(command.Value);
        var storeInitialized = false;
        foreach (var sourceId in sourceFiles)
        {
            var info = new FileInfo(sourceId);
            if (info.Length > 1024 * 1024)
                throw new UserError($"Input file exceeds the 1 MiB limit: {sourceId}");
            var text = await File.ReadAllTextAsync(sourceId, new UTF8Encoding(false, true), cancellation.Token);
            var pieces = TextChunks.Split(text);
            var chunks = new List<RagChunk>();
            foreach (var piece in pieces)
                chunks.Add(new RagChunk(chunks.Count, piece,
                    await ollama.EmbedAsync(piece, isQuery: false, cancellation.Token)));

            if (!storeInitialized)
            {
                await store.InitializeAsync(cancellation.Token);
                storeInitialized = true;
            }
            await store.ReplaceDocumentAsync(sourceId, chunks, cancellation.Token);
            ConsoleOutput.WriteIngested(Console.Out, chunks.Count, sourceId);
        }
    }
    else
    {
        await store.InitializeAsync(cancellation.Token);
        var embedding = await ollama.EmbedAsync(command.Value, isQuery: true, cancellation.Token);
        var matches = await store.SearchAsync(embedding, 3, cancellation.Token);
        if (matches.Count == 0)
            throw new UserError("No source chunks are available. Ingest a document first.");

        var prompt = Prompt.Build(command.Value, matches.Select(m => m.Text).ToArray());
        var answer = await ollama.GenerateAsync(prompt, cancellation.Token);
        ConsoleOutput.WriteAnswer(Console.Out, answer, matches);
    }
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine(cancellation.IsCancellationRequested ? "Cancelled." : "Request timed out.");
}
catch (UserError ex)
{
    Console.Error.WriteLine(ex.Message);
}
catch (HttpRequestException)
{
    Console.Error.WriteLine("Cannot reach Ollama at 127.0.0.1:11435.");
}
catch (NpgsqlException)
{
    Console.Error.WriteLine("PostgreSQL operation failed. Check the local database, password, and pgvector setup.");
}
catch (InvalidOperationException)
{
    Console.Error.WriteLine("The database store is not initialized or its embedding model/dimensions do not match.");
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException or JsonException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine("Invalid input, unreadable file, or malformed service response.");
}
return 1;
