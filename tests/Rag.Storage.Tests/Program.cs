using Npgsql;
using Rag.Storage;

const int dimensions = 768;
const string model = "nomic-embed-text:v1.5";
var password = Environment.GetEnvironmentVariable("RAG_TEST_PASSWORD");
if (string.IsNullOrEmpty(password))
{
    Console.Error.WriteLine("RAG_TEST_PASSWORD is required.");
    return 1;
}

var builder = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1",
    Port = 15432,
    Database = "rag",
    Username = "rag",
    Password = password,
};
var baseConnection = builder.ConnectionString;
var schema = "rag_test_" + Guid.NewGuid().ToString("N");
var created = false;
try
{
    // Install the extension in the real store before creating the isolated fixture schema.
    await new RagStore(baseConnection, model, dimensions).InitializeAsync();
    await using (var connection = new NpgsqlConnection(baseConnection))
    {
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\";", connection);
        await command.ExecuteNonQueryAsync();
        created = true;
    }

    builder.SearchPath = $"{schema},public";
    var isolatedConnection = builder.ConnectionString;
    var store = new RagStore(isolatedConnection, model, dimensions);
    await store.InitializeAsync();
    await store.InitializeAsync();

    var x = Vector(1, 0);
    var y = Vector(0, 1);
    var diagonal = Vector(1, 1);
    await store.ReplaceDocumentAsync("source ' A", [
        new RagChunk(0, "matching text", x),
        new RagChunk(1, "diagonal text", diagonal)
    ]);
    await store.ReplaceDocumentAsync("source B", [new RagChunk(0, "orthogonal text", y)]);

    var matches = await store.SearchAsync(x, 3);
    Require(matches.Count == 3, "insert count");
    Require(matches[0].SourceId == "source ' A" && matches[0].Ordinal == 0 &&
        matches[0].Text == "matching text", "source attribution and parameterized identifier");
    Require(matches[1].Ordinal == 1 && matches[2].SourceId == "source B", "cosine ordering");
    Near(matches[0].Distance, 0);
    Near(matches[1].Distance, 1 - 1 / Math.Sqrt(2));
    Near(matches[2].Distance, 1);
    Near(matches[1].Similarity, 1 - matches[1].Distance);
    Require((await store.SearchAsync(x, 1)).Count == 1, "limit");
    Console.WriteLine("PASS insert, source attribution and cosine retrieval");

    await store.ReplaceDocumentAsync("source ' A", [new RagChunk(0, "replacement", x)]);
    matches = await store.SearchAsync(x, 10);
    Require(matches.Count == 2 && matches[0].Text == "replacement" &&
        matches.Any(m => m.SourceId == "source B"), "replacement preserves other documents");
    Console.WriteLine("PASS document replacement");

    await ExpectDatabaseFailureAsync(() => store.ReplaceDocumentAsync("source ' A", [
        new RagChunk(0, "would be inserted first", x),
        new RagChunk(1, "invalid\0text", y)
    ]), "database failure");
    matches = await store.SearchAsync(x, 10);
    Require(matches.Count == 2 && matches[0].Text == "replacement", "transaction rollback");
    Console.WriteLine("PASS rollback after a database failure");

    var wrongModel = new RagStore(isolatedConnection, "different-model", dimensions);
    var wrongDimension = new RagStore(isolatedConnection, model, dimensions - 1);
    await ExpectFailureAsync<InvalidOperationException>(() => wrongModel.InitializeAsync(), "model initialization");
    await ExpectFailureAsync<InvalidOperationException>(() => wrongModel.SearchAsync(x, 3), "model search");
    await ExpectFailureAsync<InvalidOperationException>(() =>
        wrongModel.ReplaceDocumentAsync("source B", [new RagChunk(0, "bad", x)]), "model replacement");
    await ExpectFailureAsync<InvalidOperationException>(() => wrongDimension.InitializeAsync(), "dimension initialization");
    await ExpectFailureAsync<InvalidOperationException>(() =>
        wrongDimension.SearchAsync(new float[dimensions - 1].Select((_, i) => i == 0 ? 1f : 0f).ToArray(), 3),
        "dimension search");
    Require((await store.SearchAsync(x, 10)).Count == 2, "mismatches preserve existing data");
    Console.WriteLine("PASS persisted model and dimension mismatch");

    await ExpectFailureAsync<ArgumentException>(() => store.SearchAsync(new float[dimensions], 1), "zero vector");
    await ExpectFailureAsync<ArgumentException>(() => store.SearchAsync(new float[dimensions - 1], 1), "wrong vector length");
    var invalid = Vector(1, 0);
    invalid[1] = float.NaN;
    await ExpectFailureAsync<ArgumentException>(() => store.SearchAsync(invalid, 1), "nonfinite vector");
    await ExpectFailureAsync<ArgumentException>(() => store.SearchAsync(Vector(float.Epsilon, 0), 1), "underflowing vector");
    await ExpectFailureAsync<ArgumentException>(() => store.SearchAsync(Vector(float.MaxValue, 0), 1), "overflowing vector");
    await ExpectFailureAsync<ArgumentException>(() => store.ReplaceDocumentAsync("source B", []), "empty replacement");
    await ExpectFailureAsync<ArgumentException>(() =>
        store.ReplaceDocumentAsync("source B", [new RagChunk(1, "bad ordinal", x)]), "invalid ordinal");
    Require((await store.SearchAsync(x, 10)).Any(m => m.Text == "orthogonal text"), "invalid input preserves document");
    Console.WriteLine("PASS invalid inputs");

    await Task.WhenAll(
        store.ReplaceDocumentAsync("concurrent", [new RagChunk(0, "first", x), new RagChunk(1, "first", y)]),
        store.ReplaceDocumentAsync("concurrent", [new RagChunk(0, "second", x), new RagChunk(1, "second", y)]));
    var concurrent = (await store.SearchAsync(x, 10)).Where(m => m.SourceId == "concurrent").ToArray();
    Require(concurrent.Length == 2 && concurrent[0].Text == concurrent[1].Text, "concurrent replacement atomicity");
    Console.WriteLine("PASS concurrent document replacement");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAIL: {ex.GetType().Name}");
    return 1;
}
finally
{
    if (created)
    {
        await using var connection = new NpgsqlConnection(baseConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE;", connection);
        await command.ExecuteNonQueryAsync();
    }
}

static float[] Vector(float first, float second)
{
    var vector = new float[dimensions];
    vector[0] = first;
    vector[1] = second;
    return vector;
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void Near(double actual, double expected) =>
    Require(Math.Abs(actual - expected) < 0.00001, "cosine value");

static async Task ExpectFailureAsync<T>(Func<Task> action, string scenario) where T : Exception
{
    try
    {
        await action();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException($"Expected failure: {scenario}");
}

static async Task ExpectDatabaseFailureAsync(Func<Task> action, string scenario)
{
    try
    {
        await action();
    }
    catch (PostgresException)
    {
        return;
    }
    throw new InvalidOperationException($"Expected database failure: {scenario}");
}
