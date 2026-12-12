// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Reflection;
using Microsoft.CodeAnalysis;

namespace Nethermind.Libp2p.Generators.Protobuf;

[Generator]
public class ProtobufGenerator : ISourceGenerator
{
    private static readonly DiagnosticDescriptor GenerationFailed = new(
        id: "LIBP2P001",
        title: "Protobuf generation failed",
        messageFormat: "Protobuf generation failed for '{0}': {1}",
        category: "Protobuf",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private string? _protocLocation;

    public void Execute(GeneratorExecutionContext context)
    {
        foreach (AdditionalText file in context.AdditionalFiles)
        {
            if (!file.Path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string failure;
            try
            {
                using Process cmd = new();
                cmd.StartInfo.RedirectStandardError = true;
                cmd.StartInfo.FileName = _protocLocation;
                cmd.StartInfo.UseShellExecute = false;
                cmd.StartInfo.CreateNoWindow = true;
                cmd.StartInfo.WorkingDirectory = Path.GetDirectoryName(file.Path);
                cmd.StartInfo.Arguments = $"-I=. --csharp_out=. \"{Path.GetFileName(file.Path)}\"";
                cmd.Start();
                string errorLogs = cmd.StandardError.ReadToEnd();
                cmd.WaitForExit();
                if (cmd.ExitCode == 0)
                {
                    continue;
                }

                failure = $"protoc exited with code {cmd.ExitCode}. {errorLogs}".TrimEnd();
            }
            catch (Exception e)
            {
                failure = e.Message;
            }

            context.ReportDiagnostic(Diagnostic.Create(GenerationFailed, Location.None, file.Path, failure));
            return;
        }
    }

    public void Initialize(GeneratorInitializationContext context)
    {
        _protocLocation = Assembly.GetExecutingAssembly()?
            .GetCustomAttribute<ProtocLocationAttribute>()?
            .ProtocLocation;
    }
}
