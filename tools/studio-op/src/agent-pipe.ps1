# User-only named-pipe transport. The Node resident keeps the key and signs.
param([string]$PipeName, [int]$ParentProcessId)
$ErrorActionPreference = 'Stop'
$encoding = [System.Text.UTF8Encoding]::new($false)
$bridgeReader = [System.IO.StreamReader]::new([Console]::OpenStandardInput(), $encoding)
$bridgeWriter = [System.IO.StreamWriter]::new([Console]::OpenStandardOutput(), $encoding)
$bridgeWriter.AutoFlush = $true
$parent = [System.Diagnostics.Process]::GetProcessById($ParentProcessId)
$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
$security = [System.IO.Pipes.PipeSecurity]::new()
$security.SetAccessRuleProtection($true, $false)
$security.AddAccessRule([System.IO.Pipes.PipeAccessRule]::new($identity, [System.IO.Pipes.PipeAccessRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow))

# Queue bursts of connections while keeping the exchange with Node serial.
$pipes = [System.IO.Pipes.NamedPipeServerStream[]]::new(32)
$listeners = [System.Threading.Tasks.Task[]]::new($pipes.Length)
function Start-Listener([int]$index) {
    $pipes[$index] = [System.IO.Pipes.NamedPipeServerStream]::new(
        $PipeName, 'InOut', ($pipes.Length + 1), 'Byte', 'Asynchronous', 16384, 16384, $security)
    $listeners[$index] = $pipes[$index].WaitForConnectionAsync()
}

try {
    for ($i = 0; $i -lt $pipes.Length; $i++) { Start-Listener $i }
    $bridgeWriter.WriteLine('READY')
    $stopping = $false
    while (!$stopping -and !$parent.HasExited) {
        $index = [System.Threading.Tasks.Task]::WaitAny($listeners, 1000)
        if ($index -lt 0) { continue }
        $pipe = $pipes[$index]
        $connection = $listeners[$index]
        try {
            # Replace the listener before handling the accepted connection.
            Start-Listener $index
            try {
                [void]$connection.GetAwaiter().GetResult()
                $reader = [System.IO.StreamReader]::new($pipe, $encoding)
                $writer = [System.IO.StreamWriter]::new($pipe, $encoding)
                $writer.AutoFlush = $true
                $request = $reader.ReadLineAsync()
                if (!$request.Wait(1000)) { continue }
                $line = $request.Result
                if ($null -eq $line -or $line.Length -gt 8192) { continue }
                $bridgeWriter.WriteLine($line)
                $response = $bridgeReader.ReadLine()
                if ($null -eq $response) { break }
                $stopping = $response -eq '{"stopped":true}'
                $writer.WriteLine($response)
                # Closing a pipe can discard unread data. The client closes after it reads the reply.
                $drain = $reader.ReadAsync([char[]]::new(1), 0, 1)
                [void]$drain.Wait(1000)
            } catch {
                # A disconnected or faulty client only loses its own connection.
                [Console]::Error.WriteLine('Signer pipe connection failed.')
            }
        } finally {
            $pipe.Dispose()
        }
    }
} finally {
    foreach ($pipe in $pipes) {
        if ($null -ne $pipe) { $pipe.Dispose() }
    }
    $parent.Dispose()
}
