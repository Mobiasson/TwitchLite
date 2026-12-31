param($Out)
Add-Type -AssemblyName System.Drawing
function Round($x,$y,$w,$h,$r){ $p=New-Object Drawing.Drawing2D.GraphicsPath; $d=2*$r; $p.AddArc($x,$y,$d,$d,180,90); $p.AddArc($x+$w-$d,$y,$d,$d,270,90); $p.AddArc($x+$w-$d,$y+$h-$d,$d,$d,0,90); $p.AddArc($x,$y+$h-$d,$d,$d,90,90); $p.CloseFigure(); $p }
$big=New-Object Drawing.Bitmap 1024,1024; $g=[Drawing.Graphics]::FromImage($big); $g.SmoothingMode='AntiAlias'
$tile=Round 40 40 944 944 220
$b=New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.Point 0,0),(New-Object Drawing.Point 1024,1024),([Drawing.Color]::FromArgb(167,122,255)),([Drawing.Color]::FromArgb(84,40,190))
$g.FillPath($b,$tile)
$tri=[Drawing.PointF[]]@((New-Object Drawing.PointF 385,315),(New-Object Drawing.PointF 385,735),(New-Object Drawing.PointF 730,525))
$pen=New-Object Drawing.Pen ([Drawing.Color]::White),90; $pen.LineJoin='Round'; $g.DrawPolygon($pen,$tri); $g.FillPolygon([Drawing.Brushes]::White,$tri)
$g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(110,60,215))),700,120,220,220); $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255,77,92))),735,155,150,150)
foreach($s in 16,20,24,32,40,48,64,128,256){ $o=New-Object Drawing.Bitmap $s,$s; $h=[Drawing.Graphics]::FromImage($o); $h.InterpolationMode='HighQualityBicubic'; $h.PixelOffsetMode='HighQuality'; $a=New-Object Drawing.Imaging.ImageAttributes; $a.SetWrapMode('TileFlipXY'); $src=$big
  while($src.Width -ge 4*$s){ $n=$src.Width/2; $m=New-Object Drawing.Bitmap $n,$n; $q=[Drawing.Graphics]::FromImage($m); $q.InterpolationMode='HighQualityBilinear'; $q.PixelOffsetMode='HighQuality'; $q.DrawImage($src,0,0,$n,$n); $q.Dispose(); $src=$m }
  $h.DrawImage($src,(New-Object Drawing.Rectangle 0,0,$s,$s),0,0,$src.Width,$src.Height,'Pixel',$a); $h.Dispose(); $o.Save("$Out\$s.png") }
$v=New-Object Drawing.Bitmap 560,280; $h=[Drawing.Graphics]::FromImage($v); $h.Clear([Drawing.Color]::FromArgb(45,60,80)); $x=10; foreach($s in 256,128,48,32,24,16){ $i=[Drawing.Image]::FromFile("$Out\$s.png"); $h.DrawImage($i,$x,10,$s,$s); $x+=$s+8 }; $v.Save("$Out\preview.png")
