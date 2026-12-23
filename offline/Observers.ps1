# Offline managed-code probe. Run in a fresh pwsh process only.
param(
    [string]$Managed = $env:SCP_SL_MANAGED,
    [string]$PropertiesModule = "$Managed\UnityEngine.PropertiesModule.dll",
    [switch]$Scene
)
$ErrorActionPreference='Stop'
$Managed = (Resolve-Path $Managed).Path
$base=Split-Path $PSScriptRoot -Parent
foreach ($name in 'UnityEngine.CoreModule','UnityEngine.UIElementsModule','UnityEngine.TextRenderingModule','Mirror','Northwood.SCPSL','LabApi','Assembly-CSharp','Assembly-CSharp-firstpass','CommandSystem.Core','LiteNetLib4Mirror'){ $null=[Reflection.Assembly]::LoadFrom("$Managed\$name.dll") }
$null=[Reflection.Assembly]::LoadFrom((Resolve-Path $PropertiesModule).Path)
$lib=[Reflection.Assembly]::LoadFrom("$base\bin\Release\net48\DisplayKitBadApple.dll")
$bf=[Reflection.BindingFlags]'Public,NonPublic,Instance'
$sc=$lib.GetType('DisplayKitBadApple.Screen')
$vt=$lib.GetType('DisplayKitBadApple.Viewer')
$movie=$lib.GetType('DisplayKitBadApple.Movie').GetConstructors($bf)[0].Invoke(@($null))
$movie.Index()
$playbackType=$lib.GetType('DisplayKitBadApple.Playback')
$wait=$playbackType.GetMethod('WaitingForCanvas',$bf)
$listType=[Collections.Generic.List`1].MakeGenericType($vt)
$connections=[Mirror.NetworkServer]::connections
if ($connections.Count) { throw 'Expected isolated process' }
function New-ProbeConnection([int] $id) {
    # Unity's unmanaged time source is absent. Only use the identity fields.
    $c=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([Mirror.NetworkConnectionToClient])
    [Mirror.NetworkConnectionToClient].GetField('connectionId',$bf).SetValue($c,$id)
    $c.isReady=$true
    $c
}
foreach ($size in @(1,4,8,12,24,25)) {
    $audience=[Activator]::CreateInstance($listType)
    $playback=$playbackType.GetConstructors($bf)[0].Invoke(@($movie,$audience,0,$size))
    $s=$playbackType.GetField('screen',$bf).GetValue($playback)
    $track=$movie.ForViewers($size)
    $fps=$track.FramesPerSecond; $frames=$track.FrameCount; $capacity=$track.Capacity
    $s.Build($capacity)
    $root=$sc.GetField('canvas',$bf).GetValue($s)
    $w=[Mirror.NetworkWriter]::new()
    $root.InternalSerialize($w,$true)
    $full=$w.Position+[Mirror.NetworkMessages]::IdSize
    $elements=$root.IdToElement.Count
    if ($elements -ne (2*$capacity+2)) { throw 'Tree size mismatch' }
    $viewers=@()
    foreach ($id in 1..$size) {
        $conn=New-ProbeConnection $id
        $v=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($vt)
        $vt.GetField('Connection',$bf).SetValue($v,$conn)
        # Let DK perform spawn bookkeeping without a real transport. Then
        # inject the observer like a simulated client, including its ACK.
        $s.Subscribe($v)
        $v.SubscribedAt=1.0
        $audience.Add($v)
        $connections.Add($id,$conn)
        $root.Observers[$id]=[DisplayKit.Enums.ObserverStatus]::Constructing
        if (!$v.Connected -or $s.Ready($v)) { throw 'Incorrect initial state' }
        if ($id -gt 1 -and !$s.Ready($viewers[0])) { throw 'Another observer lost its ACK' }
        $root.Observers[$id]=[DisplayKit.Enums.ObserverStatus]::Constructed
        if (!$s.Ready($v)) { throw 'ACK was ignored' }
        $viewers+=$v
    }
    if ($root.Observers.Count -ne $size -or $root.IdToElement.Count -ne $elements) { throw 'Unexpected tree duplication' }
    if ($wait.Invoke($playback,@(1.1))) { throw 'Ready audience delayed' }
    $root.Observers[$size]=[DisplayKit.Enums.ObserverStatus]::Constructing
    if (!$wait.Invoke($playback,@(8.9))) { throw 'Did not wait for last ACK' }
    $root.Observers[$size]=[DisplayKit.Enums.ObserverStatus]::Constructed
    if ($wait.Invoke($playback,@(8.95))) { throw 'Late ACK ignored' }
    if ($root.Observers.ContainsKey($size+1)) { throw 'Unexpected late join' }
    $total=0L; $max=0; $peak=0; $rolling=0
    $first=0
    if ($Scene) {
        $first=8*$fps
        $frames=10*$fps
    }
    $window=[int[]]::new($fps)
    for ($i=0; $i -le $frames; $i++) {
        $frame=$first+[math]::Min($i,($frames-1))
        $s.Draw($movie,$track,$frame)
        $n=0; $out=$null; $bytes=0
        $root.CheckChanges([ref]$n,[ref]$out)
        if ($out) { $bytes=$out.Position; $out.Dispose() }
        if ($i -eq $frames -and $bytes) { throw 'Same frame dirtied the tree' }
        $total+=$bytes; $max=[Math]::Max($max,$bytes)
        $slot=$i % $fps
        $rolling+=$bytes-$window[$slot]
        $window[$slot]=$bytes
        $peak=[Math]::Max($peak,$rolling)
    }
    if (!$total) { throw 'No deltas generated' }
    # Drop the timed-out connection before cleanup since the transport is simulated.
    $root.Observers[$size]=[DisplayKit.Enums.ObserverStatus]::Constructing
    [void]$connections.Remove($size)
    if ($wait.Invoke($playback,@(9.1)) -or $audience.Count -ne ($size-1) -or $root.Observers.ContainsKey($size)) {
        throw 'Timeout did not remove exactly one observer'
    }
    foreach ($v in $viewers) {
        $id=$v.Id
        if ($id -eq $size) { break }
        if ($id -eq 1) { $connections[$id]=New-ProbeConnection $id }
        else { [void]$connections.Remove($id) }
        if ($v.Connected) { throw 'Stale connection accepted' }
        $s.Remove($v)
        if ($s.Ready($v) -or $root.Observers.Count -ne ($size-$id-1)) { throw 'Incorrect removal' }
        if ($id -lt ($size-1) -and !$s.Ready($viewers[$id])) { throw 'Removal affected another viewer' }
    }
    [void]$connections.Remove(1)
    $playback.Dispose()
    if ($null -ne $sc.GetField('canvas',$bf).GetValue($s) -or $root.Observers.Count) { throw 'Screen still attached' }
    "PASS observers=$size tree=$elements capacity=$capacity fps=$fps frames=$frames constructBytes=$full maxDeltaBytes=$max meanDeltaKiBs=$([math]::Round($total*$fps/$frames/1024,2)) peakRollingDeltaKiBs=$([math]::Round($peak/1024,2)) duplicateBytes=0 residualObservers=$($root.Observers.Count) detach=OK timeout=OK"
}
$movie.Dispose()
