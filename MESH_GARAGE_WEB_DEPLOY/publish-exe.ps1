$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'MESH.Garage.csproj'
$publishDir = Join-Path $PSScriptRoot 'publish\win-x64'
$exe = Join-Path $publishDir 'MESH.Garage.exe'

if (-not (Test-Path -LiteralPath $project)) {
    throw "Project file not found: $project"
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'لم يتم العثور على dotnet. ثبّت .NET 8 SDK ثم افتح PowerShell من جديد.'
}

Write-Host 'Building MESH GARAGE V2 for Windows x64...' -ForegroundColor Cyan
Write-Host "Output: $publishDir"

dotnet publish $project `
    --configuration Release `
    --framework net8.0 `
    --runtime win-x64 `
    --self-contained true `
    --output $publishDir `
    -p:UseAppHost=true `
    -p:PublishSingleFile=false

if ($LASTEXITCODE -ne 0) {
    throw 'Publish failed. راجع رسائل الخطأ أعلاه.'
}

if (-not (Test-Path -LiteralPath $exe)) {
    throw "لم يتم العثور على EXE بعد البناء: $exe"
}

Write-Host ''
Write-Host 'تم إنشاء البرنامج بنجاح!' -ForegroundColor Green
Write-Host "EXE: $exe"
Write-Host 'شغّل MESH.Garage.exe من مجلد publish\win-x64، واترك بقية ملفات المجلد بجانبه.'
