# Protobuf generator

The generator runs `protoc` from the build machine's restored `Google.Protobuf.Tools` package.
Linux Arm64 uses the native executable. Apple Silicon and Windows Arm64 use the x64
executable and require Rosetta or Windows x64 emulation, respectively. To use a different
executable, set the MSBuild property `Libp2pProtocPath` to its absolute path.

If `protoc` cannot start or rejects a schema, the build fails with `LIBP2P001` even if
a previously generated C# file is present.

## Usage

1. Add [Google.Protobuf](https://www.nuget.org/packages/Google.Protobuf) package,
   and [Nethermind.Libp2p.Generators.Protobuf](https://www.nuget.org/packages/Nethermind.Libp2p.Generators.Protobuf) as an analyzer dependency to your project
   ```xml
   ...
   <ItemGroup>
     ...
     <PackageReference Include="Google.Protobuf" Version="3.37.0" />
     <PackageReference Include="Nethermind.Libp2p.Generators.Protobuf" Version="3.37.0" />
   </ItemGroup>
   ...
   ```
1. Make sure that Google.Protobuf version matches Libp2p.Generators.Protobuf project version
1. Add a .proto file and set "Build Action" to "C# analyzer additional file" for it, "Copy to Output Directory"="Do not copy". It should look like
  `<AdditionalFiles Include="Dto\Rpc.proto" CopyToOutputDirectory="Never" />` in csproj file.
1. .cs file should be generated next to the .proto one.

## Additional notes

In case you want to use protobuf version that is more modern that is used by the generator, feel free to create an issue with request to update the version or just make a pr.
