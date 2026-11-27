using System.Text;
using Rag.Storage;

namespace Rag.ConsoleApp;

public static class ConsoleOutput
{
    public static void WriteIngested(TextWriter output, int chunkCount, string sourceId)
    {
        output.WriteLine($"Ingested {chunkCount} chunks from {EscapeControls(sourceId)}.");
    }

    public static void WriteAnswer(TextWriter output, string answer, IReadOnlyList<RagMatch> matches)
    {
        output.WriteLine($"Answer:\n{EscapeControls(answer)}\n\nRetrieved sources:");
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            output.WriteLine($"[{i + 1}] {EscapeControls(match.SourceId)} | chunk {match.Ordinal} | cosine similarity {match.Similarity:F3}");
            output.WriteLine(EscapeControls(match.Text));
        }
    }

    private static string EscapeControls(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsControl(c) && c != '\n' && c != '\t' &&
                !(c == '\r' && i + 1 < text.Length && text[i + 1] == '\n'))
                result.Append("\\u").Append(((int)c).ToString("X4"));
            else
                result.Append(c);
        }
        return result.ToString();
    }
}
