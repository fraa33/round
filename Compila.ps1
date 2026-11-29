$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
Push-Location $PSScriptRoot
try {
    & $compiler /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /out:round.exe /win32icon:src\round.ico /resource:src\round.ico,round.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll src\Scanner.cs src\Chart.cs src\MainWindow.cs
    if ($LASTEXITCODE -ne 0) { throw 'Compilazione non riuscita.' }
} finally {
    Pop-Location
}
