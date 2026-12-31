using System;
using System.IO;
using Xunit;

namespace Skaidb.Tests;

public class ServerCodeTests
{
    [Fact]
    public void ServerCodes()
    {
        string root = Environment.GetEnvironmentVariable("SKAIDB_CONFORMANCE")
            ?? Path.Combine(AppContext.BaseDirectory, "../../../../../conformance");
        foreach (string line in File.ReadLines(Path.Combine(root, "errors.tsv")))
        {
            string[] pair = line.Split('\t');
            Assert.Equal(pair[0] == "-" ? null : pair[0], new SkaidbException(pair[1]).ServerCode);
        }
    }
}
