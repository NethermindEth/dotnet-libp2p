// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Nethermind.Libp2p.Generators.Protobuf.Tests;

public class ProtobufGeneratorTests
{
    private const string ValidSchema = """
        syntax = "proto3";
        message Example { string value = 1; }
        """;

    private DirectoryInfo _directory = null!;
    private string SchemaPath => Path.Combine(_directory.FullName, "Example.proto");
    private string GeneratedPath => Path.Combine(_directory.FullName, "Example.cs");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("libp2p-protobuf-");

    [TearDown]
    public void TearDown() => _directory.Delete(recursive: true);

    [Test]
    public void Valid_schema_generates_csharp_without_diagnostics()
    {
        File.WriteAllText(SchemaPath, ValidSchema);

        Assert.That(RunGenerator(SchemaPath), Is.Empty);
        Assert.That(File.Exists(GeneratedPath), Is.True);
    }

    [Test]
    public void Unrelated_additional_file_does_not_prevent_schema_generation()
    {
        string unrelatedPath = Path.Combine(_directory.FullName, "notes.txt");
        string schemaPath = Path.Combine(_directory.FullName, "Example.PROTO");
        File.WriteAllText(unrelatedPath, "These notes are not a protobuf schema.");
        File.WriteAllText(schemaPath, ValidSchema);

        Assert.That(RunGenerator(unrelatedPath, schemaPath), Is.Empty);
        Assert.That(File.Exists(GeneratedPath), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Invalid_schema_reports_an_error(bool hasStaleGeneratedFile)
    {
        if (hasStaleGeneratedFile)
        {
            File.WriteAllText(SchemaPath, ValidSchema);
            Assert.That(RunGenerator(SchemaPath), Is.Empty);
            Assert.That(File.Exists(GeneratedPath), Is.True);
        }

        File.WriteAllText(SchemaPath, """
            syntax = "proto3";
            message Example {
            """);

        ImmutableArray<Diagnostic> diagnostics = RunGenerator(SchemaPath);

        Assert.That(diagnostics, Has.Length.EqualTo(1));
        Diagnostic diagnostic = diagnostics[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostic.Id, Is.EqualTo("LIBP2P001"));
            Assert.That(diagnostic.Severity, Is.EqualTo(DiagnosticSeverity.Error));
            Assert.That(diagnostic.GetMessage(), Does.Contain(SchemaPath));
            Assert.That(diagnostic.GetMessage(), Does.Contain("protoc exited with code 1"));
            Assert.That(diagnostic.GetMessage(), Does.Contain("Reached end of input"));
            Assert.That(File.Exists(GeneratedPath), Is.EqualTo(hasStaleGeneratedFile));
        }
    }

    private static ImmutableArray<Diagnostic> RunGenerator(params string[] paths)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ProtobufGenerator()], paths.Select(path => new TestFile(path)));
        return driver.RunGenerators(CSharpCompilation.Create("ProtobufTest")).GetRunResult().Diagnostics;
    }

    private sealed class TestFile(string path) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default)
        {
            return SourceText.From(File.ReadAllText(Path));
        }
    }
}
