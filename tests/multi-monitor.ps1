$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
[void][Reflection.Assembly]::LoadFrom((Join-Path (Split-Path $PSScriptRoot -Parent) 'dist\ScreenShift.exe'))

function Assert($condition, $message) { if (-not $condition) { throw $message } }

function Write-Int32([byte[]]$buf, [int]$offset, [int]$val) {
    [BitConverter]::GetBytes($val).CopyTo($buf, $offset)
}
function Write-UInt32([byte[]]$buf, [int]$offset, [uint32]$val) {
    [BitConverter]::GetBytes($val).CopyTo($buf, $offset)
}

function Set-Path([byte[]]$paths, [int]$idx, [uint32]$srcId, [int]$sIdx, [uint32]$tgtId, [int]$tIdx, [int]$dIdx, [uint32]$rot = 1, [int]$clone = 0xFFFF) {
    $o = $idx * 72
    Write-UInt32 $paths ($o + 8) $srcId
    Write-UInt32 $paths ($o + 12) (([uint32]$sIdx -shl 16) -bor ([uint32]$clone -band 0xFFFF))
    Write-UInt32 $paths ($o + 28) $tgtId
    Write-UInt32 $paths ($o + 32) (([uint32]$tIdx -shl 16) -bor ([uint32]$dIdx -band 0xFFFF))
    Write-UInt32 $paths ($o + 40) $rot
    Write-UInt32 $paths ($o + 68) 9
}

function Set-SourceMode([byte[]]$modes, [int]$idx, [int]$w, [int]$h, [int]$x, [int]$y) {
    $o = $idx * 64
    Write-Int32 $modes ($o + 0) 1
    Write-Int32 $modes ($o + 16) $w
    Write-Int32 $modes ($o + 20) $h
    Write-Int32 $modes ($o + 28) $x
    Write-Int32 $modes ($o + 32) $y
}

function Set-TargetMode([byte[]]$modes, [int]$idx, [int]$w, [int]$h) {
    $o = $idx * 64
    Write-Int32 $modes ($o + 0) 2
    Write-Int32 $modes ($o + 40) $w
    Write-Int32 $modes ($o + 44) $h
}

function Set-DesktopImage([byte[]]$modes, [int]$idx, [int]$pw, [int]$ph, [int]$rl, [int]$rt, [int]$rr, [int]$rb, [int]$cw, [int]$ch) {
    $o = $idx * 64
    Write-Int32 $modes ($o + 0) 3
    Write-Int32 $modes ($o + 16) $pw
    Write-Int32 $modes ($o + 20) $ph
    Write-Int32 $modes ($o + 24) $rl
    Write-Int32 $modes ($o + 28) $rt
    Write-Int32 $modes ($o + 32) $rr
    Write-Int32 $modes ($o + 36) $rb
    Write-Int32 $modes ($o + 40) 0
    Write-Int32 $modes ($o + 44) 0
    Write-Int32 $modes ($o + 48) $cw
    Write-Int32 $modes ($o + 52) $ch
}

# 1. Two-display extended topology (non-sequential mode indices + portrait display check)
$paths = New-Object byte[] (3 * 72)
$modes = New-Object byte[] (9 * 64)
# Path 0: 1920x1080 landscape at (0,0) -> t=0, s=1, d=2
Set-Path $paths 0 0 1 100 0 2 1
Set-TargetMode $modes 0 1920 1080
Set-SourceMode $modes 1 1920 1080 0 0
Set-DesktopImage $modes 2 1920 1080 0 0 1920 1080 1920 1080
# Path 1: 1440x900 landscape at (1920,0) -> t=3, s=4, d=5
Set-Path $paths 1 1 4 200 3 5 1
Set-TargetMode $modes 3 1440 900
Set-SourceMode $modes 4 1440 900 1920 0
Set-DesktopImage $modes 5 1440 900 0 0 1440 900 1440 900
# Path 2: 1920x1080 rotated 90 deg (1080x1920) at (3360,0) -> t=6, s=7, d=8
Set-Path $paths 2 2 7 300 6 8 2
Set-TargetMode $modes 6 1920 1080
Set-SourceMode $modes 7 1080 1920 3360 0
Set-DesktopImage $modes 8 1080 1920 0 0 1080 1920 1080 1920

$cfg = [ScreenShift.DisplayConfig]::FromRaw($paths, 3, $modes, 9, $false)
Assert ($cfg.Displays.Length -eq 3) 'Expected 3 parsed displays'
Assert ($cfg.Displays[0].IsPrimary -and $cfg.Displays[0].IsIdentity) 'Display 0 should be primary identity'
Assert ((-not $cfg.Displays[1].IsPrimary) -and $cfg.Displays[1].Panel -eq (New-Object Drawing.Size(1440,900))) 'Display 1 panel mismatch'
Assert ($cfg.Displays[2].IsRotated90 -and $cfg.Displays[2].Panel -eq (New-Object Drawing.Size(1080,1920)) -and $cfg.Displays[2].IsIdentity) 'Portrait display 2 should be identity'

# Selectors & cursor hit-testing
Assert ($cfg.FindDisplay('1') -eq 0) 'FindDisplay by 1-based index 1 failed'
Assert ($cfg.FindDisplay('2') -eq 1) 'FindDisplay by 1-based index 2 failed'
Assert ($cfg.FindDisplay('DISPLAY2') -eq 1) 'FindDisplay by short GDI name failed'
Assert ($cfg.FindDisplay('\\.\DISPLAY3') -eq 2) 'FindDisplay by full GDI name failed'
Assert ($cfg.FindDisplay('TARGET_200') -eq 1) 'FindDisplay by stable ID failed'
Assert ($cfg.FindDisplay('99') -eq -1) 'Invalid index should return -1'
Assert ($cfg.DisplayAtPoint((New-Object Drawing.Point(2100, 100))) -eq 1) 'DisplayAtPoint should match display 2'
Assert ($cfg.DisplayAtPoint((New-Object Drawing.Point(9999, 9999))) -eq 0) 'DisplayAtPoint fallback should return primary'

# 2. Fill mode on Display 1 leaves Display 0 and 2 untouched
$fill1 = $cfg.With(1, (New-Object Drawing.Size(1440,900)), (New-Object Drawing.Rectangle(100, 50, 1200, 750)))
Assert ($fill1.Displays[0].IsIdentity) 'Shifting display 1 altered display 0'
Assert (-not $fill1.Displays[1].IsIdentity -and $fill1.Displays[1].Region.X -eq 100) 'Display 1 region not updated'
Assert ($fill1.Displays[2].IsIdentity -and $fill1.Displays[2].Position.X -eq 3360) 'Fill mode shifted display 2 unexpectedly'

# 3. Crisp mode on Display 0 repacks Display 1 and Display 2 with no gaps; WithIdentity restores exact layout
$crisp0 = $cfg.With(0, (New-Object Drawing.Size(1280,720)), (New-Object Drawing.Rectangle(320, 180, 1280, 720)))
Assert ($crisp0.Displays[0].Desktop -eq (New-Object Drawing.Size(1280,720))) 'Display 0 desktop not updated'
Assert ($crisp0.Displays[0].Position -eq (New-Object Drawing.Point(0,0))) 'Primary moved off (0,0)'
Assert ($crisp0.Displays[1].Position -eq (New-Object Drawing.Point(1280,0))) "Display 1 expected at x=1280, got $($crisp0.Displays[1].Position)"
Assert ($crisp0.Displays[2].Position -eq (New-Object Drawing.Point(2720,0))) "Display 2 expected at x=2720, got $($crisp0.Displays[2].Position)"

$restored = $crisp0.WithIdentity(0)
Assert ($restored.Displays[0].IsIdentity) 'WithIdentity failed to restore display 0'
Assert ($restored.Displays[1].Position -eq (New-Object Drawing.Point(1920,0))) 'Display 1 did not return to x=1920'
Assert ($restored.Displays[2].Position -eq (New-Object Drawing.Point(3360,0))) 'Display 2 did not return to x=3360'

# Chaining shifts + WithAllIdentity
$both = $crisp0.With(1, (New-Object Drawing.Size(1280,800)), (New-Object Drawing.Rectangle(80, 50, 1280, 800)))
Assert ((-not $both.Displays[0].IsIdentity) -and (-not $both.Displays[1].IsIdentity)) 'Chained shifts failed'
Assert ($both.Displays[2].Position -eq (New-Object Drawing.Point(2560,0))) 'Chained crisp shifts mispacked display 2'
$resetAll = $both.WithAllIdentity()
Assert ($resetAll.Displays[0].IsIdentity -and $resetAll.Displays[1].IsIdentity -and $resetAll.Displays[2].IsIdentity) 'WithAllIdentity failed'
Assert ($resetAll.Displays[1].Position.X -eq 1920 -and $resetAll.Displays[2].Position.X -eq 3360) 'WithAllIdentity positions not restored'

# 4. Cloned displays detection & peer clip synchronization
$cPaths = New-Object byte[] (2 * 72)
$cModes = New-Object byte[] (5 * 64)
Set-Path $cPaths 0 0 1 10 0 2 1 0
Set-Path $cPaths 1 0 1 20 3 4 1 0
Set-TargetMode $cModes 0 1920 1080
Set-SourceMode $cModes 1 1920 1080 0 0
Set-DesktopImage $cModes 2 1920 1080 0 0 1920 1080 1920 1080
Set-TargetMode $cModes 3 1920 1080
Set-DesktopImage $cModes 4 1920 1080 0 0 1920 1080 1920 1080
$cloned = [ScreenShift.DisplayConfig]::FromRaw($cPaths, 2, $cModes, 5, $false)
Assert ($cloned.Displays[0].IsCloned -and $cloned.Displays[1].IsCloned) 'Cloned displays not detected'
$clonedShifted = $cloned.With(0, (New-Object Drawing.Size(1280,720)), (New-Object Drawing.Rectangle(100, 100, 1280, 720)))
Assert ($clonedShifted.Displays[0].Desktop -eq (New-Object Drawing.Size(1280,720))) 'Cloned source update failed'
Assert ($clonedShifted.Displays[1].Region -eq (New-Object Drawing.Rectangle(0, 0, 1920, 1080))) 'Clone peer region should remain full panel'

# 5. RepackPositions edge topologies
# Left-of-primary shrinks -> primary stays at (0,0), left monitor slides right to stay flush
$leftRects = [Drawing.Rectangle[]]@(
    (New-Object Drawing.Rectangle(-1440, 0, 1440, 900)),
    (New-Object Drawing.Rectangle(0, 0, 1920, 1080)),
    (New-Object Drawing.Rectangle(1920, 0, 1920, 1080))
)
$packedLeft = [ScreenShift.DisplayConfig]::RepackPositions($leftRects, 0, (New-Object Drawing.Size(1024, 640)))
Assert ($packedLeft[1].Location -eq (New-Object Drawing.Point(0, 0))) 'Primary moved off (0,0) when left monitor shrank'
Assert ($packedLeft[0].Right -eq 0 -and $packedLeft[0].X -eq -1024) "Left monitor not flush with primary: $($packedLeft[0])"
Assert ($packedLeft[2].X -eq 1920) 'Right monitor moved unexpectedly'

# Above-primary shrinks -> primary stays at (0,0), top monitor slides down
$topRects = [Drawing.Rectangle[]]@(
    (New-Object Drawing.Rectangle(0, -900, 1440, 900)),
    (New-Object Drawing.Rectangle(0, 0, 1920, 1080))
)
$packedTop = [ScreenShift.DisplayConfig]::RepackPositions($topRects, 0, (New-Object Drawing.Size(1024, 640)))
Assert ($packedTop[1].Location -eq (New-Object Drawing.Point(0, 0))) 'Primary moved off (0,0) when top monitor shrank'
Assert ($packedTop[0].Bottom -eq 0 -and $packedTop[0].Y -eq -640) "Top monitor not flush with primary: $($packedTop[0])"

# L-shape: M0 above [M2][M3], shrink M0 -> M2 and M3 shift up without horizontal overlap
$lRects = [Drawing.Rectangle[]]@(
    (New-Object Drawing.Rectangle(0, 0, 1920, 1080)),
    (New-Object Drawing.Rectangle(0, 1080, 1920, 1080)),
    (New-Object Drawing.Rectangle(1920, 1080, 1920, 1080))
)
$packedL = [ScreenShift.DisplayConfig]::RepackPositions($lRects, 0, (New-Object Drawing.Size(1280, 720)))
Assert ($packedL[1].Location -eq (New-Object Drawing.Point(0, 720))) "L-shape M1 expected (0,720), got $($packedL[1])"
Assert ($packedL[2].Location -eq (New-Object Drawing.Point(1920, 720))) "L-shape M2 expected (1920,720), got $($packedL[2])"
Assert (-not $packedL[1].IntersectsWith($packedL[2])) 'L-shape monitors overlapped'

# Vertically offset neighbor stays edge-connected when primary shrinks vertically
$offRects = [Drawing.Rectangle[]]@(
    (New-Object Drawing.Rectangle(0, 0, 1920, 1080)),
    (New-Object Drawing.Rectangle(1920, 800, 1440, 900))
)
$packedOff = [ScreenShift.DisplayConfig]::RepackPositions($offRects, 0, (New-Object Drawing.Size(1280, 720)))
Assert ($packedOff[1].X -eq 1280 -and $packedOff[1].Top -lt $packedOff[0].Bottom) "Offset neighbor detached: $($packedOff[1])"

# 6. SettingsStore parsing, legacy compatibility, migration, and per-display save/remove
$v11 = [ScreenShift.SettingsStore]::Parse("100 50 fill")
$s = New-Object ScreenShift.ShiftSettings
Assert ([ScreenShift.SettingsStore]::TryGetForDisplay($v11, $cfg.Displays[0], 3, [ref]$s)) 'Legacy v1.1 should match primary'
Assert ($s.CutLeft -eq 100 -and $s.CutBottom -eq 50 -and -not $s.Crisp) 'Legacy v1.1 values wrong'
Assert (-not [ScreenShift.SettingsStore]::TryGetForDisplay($v11, $cfg.Displays[1], 3, [ref]$s)) 'Legacy v1.1 should not match secondary'

$v12 = [ScreenShift.SettingsStore]::Parse("10 20 30 40 crisp")
Assert ([ScreenShift.SettingsStore]::TryGetForDisplay($v12, $cfg.Displays[0], 1, [ref]$s)) 'Legacy v1.2 should match single display'
Assert ($s.CutLeft -eq 10 -and $s.CutTop -eq 20 -and $s.CutRight -eq 30 -and $s.CutBottom -eq 40 -and $s.Crisp) 'Legacy v1.2 values wrong'

$tmpFile = Join-Path ([IO.Path]::GetTempPath()) ("screenshift-test-" + [Guid]::NewGuid().ToString('N') + ".txt")
try {
    [IO.File]::WriteAllText($tmpFile, "10 20 30 40 fill")
    # Saving display 1 should migrate legacy entry to display 0 (primary) instead of losing it
    [ScreenShift.SettingsStore]::SaveDisplay($tmpFile, $cfg.Displays[1].Id, (New-Object ScreenShift.ShiftSettings(5, 6, 7, 8, $true)), $cfg.Displays)
    $loaded = [ScreenShift.SettingsStore]::Load($tmpFile)
    Assert ($loaded.Count -eq 2) "Expected 2 migrated entries, got $($loaded.Count)"
    Assert ([ScreenShift.SettingsStore]::TryGetForDisplay($loaded, $cfg.Displays[0], 3, [ref]$s) -and $s.CutLeft -eq 10) 'Migrated primary entry lost'
    Assert ([ScreenShift.SettingsStore]::TryGetForDisplay($loaded, $cfg.Displays[1], 3, [ref]$s) -and $s.CutLeft -eq 5 -and $s.Crisp) 'Saved secondary entry wrong'

    [ScreenShift.SettingsStore]::RemoveDisplay($tmpFile, $cfg.Displays[1].Id, $cfg.Displays)
    $afterRemove1 = [ScreenShift.SettingsStore]::Load($tmpFile)
    Assert ($afterRemove1.Count -eq 1 -and [ScreenShift.SettingsStore]::TryGetForDisplay($afterRemove1, $cfg.Displays[0], 3, [ref]$s)) 'Removing display 1 affected display 0'

    [ScreenShift.SettingsStore]::RemoveDisplay($tmpFile, $cfg.Displays[0].Id, $cfg.Displays)
    Assert (-not (Test-Path $tmpFile)) 'Settings file should be deleted when last entry is removed'
} finally {
    if (Test-Path $tmpFile) { Remove-Item -Force $tmpFile }
}

# 7. Overlay multi-monitor keyboard switching and rendering
$bounds = New-Object Drawing.Rectangle(1920, 0, 1440, 900)
$overlay = New-Object ScreenShift.Overlay($bounds, '\\.\DISPLAY2', 'Display 2 of 3: DISPLAY2 (1440x900)', 1, 3, 0, 0, 0, 0, $false)
try {
    $method = [ScreenShift.Overlay].GetMethod('ProcessCmdKey', [Reflection.BindingFlags]'Instance,NonPublic')
    function Press([Windows.Forms.Keys]$key) {
        $parameters = @((New-Object Windows.Forms.Message).PSObject.BaseObject, $key)
        [void]$method.Invoke($overlay, $parameters)
    }

    Press ([Windows.Forms.Keys]::Control -bor [Windows.Forms.Keys]::Space)
    Assert ($overlay.SwitchTarget -eq -1) 'Ctrl+Space must not switch displays'
    Press ([Windows.Forms.Keys]::D2)
    Assert ($overlay.SwitchTarget -eq -1) 'Pressing current display digit must be a no-op'
    Press ([Windows.Forms.Keys]::Space)
    Assert ($overlay.SwitchTarget -eq 2 -and $overlay.DialogResult -eq [Windows.Forms.DialogResult]::Ignore) 'Space should switch to next display'
    Press ([Windows.Forms.Keys]::Shift -bor [Windows.Forms.Keys]::Space)
    Assert ($overlay.SwitchTarget -eq 0) 'Shift+Space should switch to previous display'
    Press ([Windows.Forms.Keys]::NumPad3)
    Assert ($overlay.SwitchTarget -eq 2) 'NumPad3 should jump to display index 2'

    $bitmap = New-Object Drawing.Bitmap(1440, 900)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        [ScreenShift.L]::Russian = $false
        [ScreenShift.Overlay]::Render($graphics, $bounds.Size, '\\.\DISPLAY2', 'Display 2 of 3: DISPLAY2 (1440x900)   (Space or 1-3 to switch)', 40, 20, 60, 30, $false)
        [ScreenShift.L]::Russian = $true
        [ScreenShift.Overlay]::Render($graphics, $bounds.Size, '\\.\DISPLAY2', 'Display 2 / 3 (RU)', 40, 20, 60, 30, $false)
    } finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
} finally {
    $overlay.Dispose()
}

'PASS: multi-monitor CCD parsing, rotation/clone handling, neighbor repacking, settings migration, and overlay display switching. No display settings changed.'
