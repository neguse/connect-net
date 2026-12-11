using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ConnectNet.Validation.Internal.Re2;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// The RE2 of this library against Go's regexp package, which is the RE2 protovalidate-go
/// matches with. Re2Corpus.jsonl holds random patterns and inputs with what Go answers,
/// written by tools/re2-reference/corpus for seed 1 and 2000 patterns.
/// </summary>
public class Re2CorpusTests
{
    [Fact]
    public void EveryPatternCompilesAndAnswers_AsGoDoes()
    {
        var differences = new List<string>();
        int patterns = 0, compiled = 0, inputs = 0, matched = 0;
        foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Re2Corpus.jsonl")))
        {
            using var entry = JsonDocument.Parse(line);
            var pattern = entry.RootElement.GetProperty("pattern").GetString()!;
            var compiles = entry.RootElement.GetProperty("compiles").GetBoolean();
            patterns++;

            var program = Re2Program.Compile(pattern, out var error, out _);
            if ((program != null) != compiles)
            {
                differences.Add($"{JsonSerializer.Serialize(pattern)} compiles in Go: {compiles}, here: {program != null} ({error})");
                continue;
            }
            if (program == null)
                continue;
            compiled++;

            var texts = entry.RootElement.GetProperty("inputs");
            var answers = entry.RootElement.GetProperty("matches");
            for (var i = 0; i < texts.GetArrayLength(); i++)
            {
                var text = texts[i].GetString()!;
                var expected = answers[i].GetBoolean();
                inputs++;
                if (expected)
                    matched++;
                if (program.IsMatch(text) != expected)
                    differences.Add($"{JsonSerializer.Serialize(pattern)} matches {JsonSerializer.Serialize(text)} in Go: {expected}");
            }
        }

        Assert.Empty(differences);
        // The corpus is the one described: patterns Go compiles and rejects, inputs that match and do not.
        Assert.Equal(2000, patterns);
        Assert.InRange(compiled, 1000, 1999);
        Assert.InRange(matched, inputs / 4, 3 * inputs / 4);
    }
}
