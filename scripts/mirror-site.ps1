# mirror-site.ps1
# Mirror fj.need.run build output into MapleLog.Desktop/wwwroot for offline local hosting.
# Only mirrors static assets; does NOT modify app logic. Upload/rank/remote modules are kept intact.
param(
  [string]$SiteRoot = "https://fj.need.run",
  [string]$OutDir   = ""
)
$ErrorActionPreference = "Stop"
if (-not $OutDir) {
  $OutDir = Join-Path $PSScriptRoot "..\MapleLog.Desktop\wwwroot"
}
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }

function Fetch([string]$url, [string]$out) {
  $dir = Split-Path $out
  if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
  if (Test-Path $out) { return }
  $tries = 0
  while ($tries -lt 6) {
    $tries++
    try {
      Invoke-WebRequest -Uri $url -OutFile $out -UseBasicParsing -TimeoutSec 90 -Headers @{ "User-Agent" = "Mozilla/5.0" }
      # Validate: JS/CSS must not be an error page
      if ($out -match '\.(js|css)$') {
        $c = Get-Content $out -Raw -ErrorAction SilentlyContinue
        if ($c -match 'Too Many Requests|__ESA_ERROR_PAGE_INFO|Performance & Security by ESA') {
          Remove-Item $out -Force -ErrorAction SilentlyContinue
          throw "error page"
        }
      }
      return
    } catch {
      if (Test-Path $out) { Remove-Item $out -Force -ErrorAction SilentlyContinue }
      $wait = [math]::Min(20000, 1000 * [math]::Pow(2, $tries))
      Write-Warning "retry $url ($tries) after ${wait}ms"
      Start-Sleep -Milliseconds $wait
    }
  }
  Write-Warning "GAVEUP $url"
}

# 1) Entry HTML and root assets
Fetch "$SiteRoot/"            (Join-Path $OutDir "index.html")
Fetch "$SiteRoot/manifest.webmanifest" (Join-Path $OutDir "manifest.webmanifest")
Fetch "$SiteRoot/favicon.png" (Join-Path $OutDir "favicon.png")
Fetch "$SiteRoot/icon-192.png" (Join-Path $OutDir "icon-192.png")
Fetch "$SiteRoot/icon-512.png" (Join-Path $OutDir "icon-512.png")

# 2) Collect /assets/* references from entry HTML
$html = Get-Content (Join-Path $OutDir "index.html") -Raw
$assets = [regex]::Matches($html, '(?:src|href)="(/?assets/[^"]+)"') | ForEach-Object { $_.Groups[1].Value.TrimStart('/') } | Sort-Object -Unique
Write-Host "Entry referenced assets: $($assets.Count)"
foreach ($a in $assets) {
  Fetch "$SiteRoot/$a" (Join-Path $OutDir $a)
}

# 3) Recursively fetch imported JS/CSS sub-chunks (handles ./assets/ and /assets/ forms)
$seen = [System.Collections.Generic.HashSet[string]]::new()
$round = 0
do {
  $round++
  $newOnes = @()
  foreach ($f in (Get-ChildItem (Join-Path $OutDir "assets") -ErrorAction SilentlyContinue)) {
    $txt = Get-Content $f.FullName -Raw
    $refs = [regex]::Matches($txt, '(?:["\x27])([.\w/-]*?assets/[.\w/-]+\.(?:js|css))(?:["\x27])') | ForEach-Object { $_.Groups[1].Value }
    foreach ($r in $refs) {
      $rel = $r.TrimStart('.').TrimStart('/')
      if ($rel -and $seen.Add($rel)) { $newOnes += $rel }
    }
  }
  if ($newOnes.Count -eq 0) { break }
  foreach ($rel in $newOnes) { Fetch "$SiteRoot/$rel" (Join-Path $OutDir $rel) }
  Write-Host "Round ${round}: added $($newOnes.Count) sub-assets"
} while ($round -lt 8)

# 3b) Fetch known non-JS asset directories referenced at runtime (icons, stream-assets, etc.)
# These are requested by the page but not discovered by JS-import scanning.
$StaticDirs = @("stream-assets", "buff-preview", "assets/images", "icon/item")
foreach ($d in $StaticDirs) {
  # We cannot enumerate remote dirs; instead fetch the specific files the JS references
  # by scanning all mirrored JS/CSS for absolute or relative image paths under these dirs.
  $pattern = [regex]::Escape($d) + '/[.\w/-]+\.(?:png|svg|jpg|jpeg|webp|gif|ico)'
  $found = [System.Collections.Generic.HashSet[string]]::new()
  foreach ($f in (Get-ChildItem $OutDir -Recurse -File -Include *.js,*.css -ErrorAction SilentlyContinue)) {
    $txt = Get-Content $f.FullName -Raw
    foreach ($m in [regex]::Matches($txt, $pattern)) {
      # take the static prefix (strip any ${...} template parts) and try common names
      $raw = $m.Value
      if ($raw -match '\$\{|`\$\{') { continue } # skip pure-template paths; handled below
      if ($found.Add($raw)) { Fetch "$SiteRoot$raw" (Join-Path $OutDir $raw.TrimStart('/')) }
    }
  }
  Write-Host "Static dir ${d}: discovered $($found.Count) literal files"
}

# 3c) Template-driven icons: the app builds paths like /stream-assets/exp.png,
# /buff-preview/bless.png, /icon/item/<id>.png. Fetch the fixed names we know from JS.
$KnownImages = @(
  "/stream-assets/exp.png", "/stream-assets/mesos.png", "/stream-assets/hp.png",
  "/stream-assets/mp.png", "/stream-assets/mushroom.png", "/stream-assets/maple-leaf.png",
  "/stream-assets/fairy-blessing.png",
  "/buff-preview/bless.png", "/buff-preview/sharp-eyes.png", "/buff-preview/maple-warrior.png",
  "/assets/images/brand/logo_lit.png"
)
foreach ($img in $KnownImages) {
  Fetch "$SiteRoot/$img" (Join-Path $OutDir $img.TrimStart('/'))
}

# 3d) Scan all mirrored CSS + JS for url(...) and background images (fonts, images)
foreach ($f in (Get-ChildItem $OutDir -Recurse -File -Include *.css -ErrorAction SilentlyContinue)) {
  $txt = Get-Content $f.FullName -Raw
  foreach ($m in [regex]::Matches($txt, 'url\(["\x27]?([^)"\x27]+\.(?:png|svg|jpg|jpeg|webp|gif|ico|woff2?|ttf|otf))["\x27]?\)')) {
    $rel = $m.Groups[1].Value.TrimStart('.', '/')
    Fetch "$SiteRoot/$rel" (Join-Path $OutDir $rel)
  }
}

$total = (Get-ChildItem $OutDir -Recurse -File).Count
$sum = (Get-ChildItem $OutDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
$size = [math]::Round($sum / 1MB, 1)
Write-Host "Mirror done: $total files, ~$size MB -> $OutDir"
