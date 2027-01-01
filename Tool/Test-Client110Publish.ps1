#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Game,
    [Parameter(Mandatory)][string]$Gateway
)

$ErrorActionPreference = 'Stop'

# Read the actual output without loading application code or resolving dependencies.
function Test-PublishedTypes([string]$Path, [string[]]$Required, [string[]]$Excluded) {
    $stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $Path).Path)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $md = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($handle in $md.TypeDefinitions) {
                $type = $md.GetTypeDefinition($handle)
                $name = $md.GetString($type.Name)
                $parent = $type.GetDeclaringType()
                if (!$parent.IsNil) {
                    $name = $md.GetString($md.GetTypeDefinition($parent).Name) + '+' + $name
                }
                [void]$names.Add($name)
            }
            foreach ($name in $Required) {
                if (!$names.Contains($name)) { throw "$Path missing $name" }
            }
            foreach ($name in $Excluded) {
                if ($names.Contains($name)) { throw "$Path contains $name" }
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
    Write-Output "PASS $Path"
}

Test-PublishedTypes "$Game/Serve100.Host.dll" @(
    'GameplayRoutes', 'Client110DirectAdmission', 'CloudDirectAdmissionRejectedException',
    'LocalClient100HandshakeModule', 'Client110FestivalItemsModule+AuraTeleportHandler', 'Client110FestivalItemsModule', 'Client110GrowthSupportModule'
) @(
    'Client100GameplayRoutes', 'LocalLevel100CapsuleModule', 'LocalClient100HandshakeModule+AuraTeleportHandler',
    'CloudDirectAdmission', 'CloudDirectTicket'
)
Test-PublishedTypes "$Game/Serve100.Protocol.dll" @('LocalChannelInformationPackets') @(
    'LauncherCompatibility', 'ClientDispatchView', 'LocalAvatarBoxPackets', 'LocalAvatarBoxSelection', 'LocalAvatarBoxRequest'
)
Test-PublishedTypes "$Gateway/HF100.CloudGateway.dll" @('Client110DirectGateway', 'Client110NativeTicket') @(
    'CloudDirectGateway', 'CloudDirectTicket', 'DirectLaunchAdmission'
)
foreach ($root in $Game, $Gateway) {
    Test-PublishedTypes "$root/Serve100.Infrastructure.dll" @('PvfResourceProvider') @('Client100Envelope')
    Test-PublishedTypes "$root/Serve100.Game.dll" @('LocalLevel100CapsuleRules', 'LocalLevel100CapsuleCommand') @()
}
