# Draws App\RigQueue.ico: three queue tracks, one of them running. Only needed when the icon should change.
Add-Type -AssemblyName System.Drawing
$images = foreach ($size in 16, 24, 32, 48, 64, 256) {
  $bmp = New-Object Drawing.Bitmap $size, $size
  $g = [Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'
  $u = $size / 16.0
  function Add-Bar([double]$x, [double]$y, [double]$w, [double]$h, [double]$r, [string]$color) {
    $d = 2 * $r * $u
    $p = New-Object Drawing.Drawing2D.GraphicsPath
    $p.AddArc($x*$u, $y*$u, $d, $d, 180, 90); $p.AddArc(($x+$w)*$u-$d, $y*$u, $d, $d, 270, 90)
    $p.AddArc(($x+$w)*$u-$d, ($y+$h)*$u-$d, $d, $d, 0, 90); $p.AddArc($x*$u, ($y+$h)*$u-$d, $d, $d, 90, 90)
    $p.CloseFigure()
    $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.ColorTranslator]::FromHtml($color))), $p)
  }
  Add-Bar 0.5 0.5 15 15 3 '#0F4A96'
  Add-Bar 3 3.4 10 2.4 0.8 '#FFFFFF'
  Add-Bar 3 6.8 6.4 2.4 0.8 '#84B9F3'
  Add-Bar 3 10.2 4 2.4 0.8 '#84B9F3'
  $ms = New-Object IO.MemoryStream
  $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
  [pscustomobject]@{ Size = $size; Data = $ms.ToArray() }
}
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($i in $images) {
  $s = [byte]($i.Size % 256)
  $w.Write($s); $w.Write($s); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
  $w.Write([uint32]$i.Data.Length); $w.Write([uint32]$offset)
  $offset += $i.Data.Length
}
foreach ($i in $images) { $w.Write([byte[]]$i.Data) }
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot '..\App\RigQueue.ico'), $out.ToArray())
