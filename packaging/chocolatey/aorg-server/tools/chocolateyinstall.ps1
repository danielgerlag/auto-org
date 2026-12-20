$ErrorActionPreference = 'Stop'

$toolsDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
$packageArgs = @{
  packageName    = $env:ChocolateyPackageName
  unzipLocation  = $toolsDir
  url64bit       = 'https://github.com/danielgerlag/auto-org/releases/download/v__RELEASE_VERSION__/aorg-server-win-x64.zip'
  checksum64     = '__SHA256__'
  checksumType64 = 'sha256'
}

Install-ChocolateyZipPackage @packageArgs
