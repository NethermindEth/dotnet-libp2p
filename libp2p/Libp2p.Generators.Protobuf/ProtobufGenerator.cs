// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Diagnostics;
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

    public void Execute(GeneratorExecutionContext context)
    {
        context.AnalyzerConfigOptions.GlobalOptions.TryGetValue("build_property.Libp2pProtocPath", out string? protocPath);
        foreach (AdditionalText file in context.AdditionalFiles)
        {
            if (!file.Path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(protocPath))
            {
                context.ReportDiagnostic(Diagnostic.Create(GenerationFailed, Location.None, file.Path,
                    "Could not resolve protoc for this host. Restore Google.Protobuf.Tools or set Libp2pProtocPath."));
                return;
            }

            string failure;
            try
            {
                using Process cmd = new();
                cmd.StartInfo.RedirectStandardError = true;
                cmd.StartInfo.FileName = protocPath;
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
    }
}
