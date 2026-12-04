# Builds dist\ClaudeSessionWidget.exe with the C# compiler that ships with Windows. No downloads needed.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$icon = Join-Path $root 'app.ico'
New-Item -ItemType Directory -Force $dist | Out-Null

# App icon: dark rounded square with three "session" rows, drawn at the sizes Windows asks for.
$sizes = 16, 24, 32, 48, 64, 256
$images = foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.ScaleTransform($size / 64.0, $size / 64.0)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(2, 2, 24, 24, 180, 90); $path.AddArc(38, 2, 24, 24, 270, 90)
    $path.AddArc(38, 38, 24, 24, 0, 90); $path.AddArc(2, 38, 24, 24, 90, 90); $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(217, 119, 87))), $path)
    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $dark = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(27, 27, 31))
    foreach ($y in 13, 27, 41) {
        $g.FillEllipse($dark, 13, $y, 10, 10)
        $g.FillRectangle($white, 28, ($y + 2), 23, 6)
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}
$out = New-Object System.IO.BinaryWriter([System.IO.File]::Create($icon))
$out.Write([uint16]0); $out.Write([uint16]1); $out.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = [byte]($sizes[$i] % 256)   # 0 means 256
    $out.Write($dim); $out.Write($dim); $out.Write([byte]0); $out.Write([byte]0)
    $out.Write([uint16]1); $out.Write([uint16]32)
    $out.Write([uint32]$images[$i].Length); $out.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $out.Write([byte[]]$img) }
$out.Dispose()

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$exe = Join-Path $dist 'ClaudeSessionWidget.exe'
& $csc /nologo /target:winexe /platform:anycpu /optimize+ "/out:$exe" "/win32icon:$icon" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /r:System.Web.Extensions.dll /r:Microsoft.CSharp.dll (Join-Path $root 'ClaudeSessionWidget.cs')
if ($LASTEXITCODE -ne 0) { throw "Compile failed ($LASTEXITCODE)" }
"Built $exe ($([math]::Round((Get-Item $exe).Length / 1KB)) KB)"
