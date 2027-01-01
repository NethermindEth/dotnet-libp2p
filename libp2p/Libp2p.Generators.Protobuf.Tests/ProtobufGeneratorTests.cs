// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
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

    [TestCase("linux-Arm64", "linux_aarch64", "protoc")]
    [TestCase("osx-Arm64", "macosx_x64", "protoc")]
    [TestCase("win-Arm64", "windows_x64", "protoc.exe")]
    public async Task Arm64_hosts_resolve_a_packaged_executable(string host, string platform, string executable)
    {
        string targets = Path.Combine(Metadata("GeneratorProject"), "Nethermind.Libp2p.Generators.Protobuf.targets");
        string tools = Path.Combine(Metadata("PackageRoot"), "google.protobuf.tools", Metadata("ProtobufVersion"));
        string path = await Dotnet(_directory.FullName, true, "msbuild", targets, "-getProperty:Libp2pProtocPath",
            $"-p:PkgGoogle_Protobuf_Tools={tools}", $"-p:_Libp2pHost={host}");

        Assert.That(path.Trim(), Is.EqualTo(Path.Combine(tools, "tools", platform, executable)));
        Assert.That(File.Exists(path.Trim()), Is.True);
    }

    [Test]
    public async Task Packed_generator_uses_the_consumer_cache()
    {
        string publisher = Path.Combine(_directory.FullName, "publisher cache");
        string consumer = Path.Combine(_directory.FullName, "consumer cache");
        string feed = Path.Combine(_directory.FullName, "feed");
        string version = Metadata("ProtobufVersion");
        string packages = Metadata("PackageRoot");

        // Use the already restored packages as an offline feed, with isolated caches and build outputs.
        await Dotnet(publisher, true, "pack", Metadata("GeneratorProject"), "--artifacts-path",
            Path.Combine(_directory.FullName, "artifacts"), "-o", feed, $"-p:RestoreSources={packages}",
            $"-p:PackageVersion={version}-test");
        Directory.Move(Path.Combine(publisher, "google.protobuf.tools"), Path.Combine(_directory.FullName, "hidden"));

        File.WriteAllText(Path.Combine(_directory.FullName, "Consumer.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultItems>false</EnableDefaultItems>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Nethermind.Libp2p.Generators.Protobuf" Version="{{version}}-test" />
                <PackageReference Include="Google.Protobuf" Version="{{version}}" />
                <AdditionalFiles Include="Example.proto" />
                <Compile Include="Example.cs;Usage.cs" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(SchemaPath, ValidSchema);
        Assert.That(RunGenerator(SchemaPath), Is.Empty);
        File.WriteAllText(Path.Combine(_directory.FullName, "Usage.cs"), "class Usage { public Example Message = new(); }");
        await Dotnet(consumer, true, "build", "--source", feed, "--source", packages);

        File.WriteAllText(SchemaPath, "syntax = \"proto3\"; message Example {");
        string invalid = await Dotnet(consumer, false, "build", "--no-restore");
        Assert.That(invalid, Does.Contain("LIBP2P001").And.Contain("protoc exited"));

        Directory.Move(Path.Combine(consumer, "google.protobuf.tools"), Path.Combine(_directory.FullName, "missing"));
        File.WriteAllText(SchemaPath, ValidSchema);
        string missing = await Dotnet(consumer, false, "build", "--no-restore");
        Assert.That(missing, Does.Contain("LIBP2P001").And.Contain("consumer cache"));
    }

    private async Task<string> Dotnet(string cache, bool expectSuccess, params string[] arguments)
    {
        ProcessStartInfo start = new("dotnet")
        {
            WorkingDirectory = _directory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.Environment["NUGET_PACKAGES"] = cache;
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        // Release analyzer files before deleting the temporary caches on Windows.
        start.ArgumentList.Add("-p:UseSharedCompilation=false");

        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string output = await stdout + await stderr;
        Assert.That(process.ExitCode == 0, Is.EqualTo(expectSuccess), output);
        return output;
    }

    private static string Metadata(string key) => typeof(ProtobufGeneratorTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == key).Value!;

    private static ImmutableArray<Diagnostic> RunGenerator(params string[] paths)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ProtobufGenerator()], paths.Select(path => new TestFile(path)), optionsProvider: new TestOptionsProvider());
        return driver.RunGenerators(CSharpCompilation.Create("ProtobufTest")).GetRunResult().Diagnostics;
    }

    private sealed class TestOptionsProvider : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new TestOptions();
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class TestOptions : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = Metadata("ProtocPath");
            return key == "build_property.Libp2pProtocPath";
        }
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
