param([string]$Manifest, [string]$Out, [int]$Parallelism = 4, [string]$Variants = "current,adversarial")
$ErrorActionPreference = 'Stop'
$env:AQUEEN_LEDGER_HMAC_KEY = [Environment]::GetEnvironmentVariable('AQUEEN_LEDGER_HMAC_KEY', 'User')
$env:ModelGateway__Provider = 'claude-cli'
$env:ClaudeCliSettings__Model = 'sonnet'
$env:ClaudeCliSettings__TimeoutSeconds = '240'
$env:AQUEEN_JUDGE_REPLAY_MANIFEST = $Manifest
$env:AQUEEN_JUDGE_REPLAY_OUT = $Out
$env:AQUEEN_JUDGE_REPLAY_PARALLELISM = "$Parallelism"
$env:AQUEEN_JUDGE_REPLAY_VARIANTS = $Variants
dotnet test D:/Git/_wt/aqueen-AB800/AQueenAppTest/AQueenAppTest.csproj -c Release --no-build --filter "FullyQualifiedName~CriticJudgeReplayTests" 2>&1 | Select-Object -Last 15
