<#
.SYNOPSIS
Records the SHA-256 of every Gradle artifact the CI and release builds resolve in gradle/verification-metadata.xml.

.DESCRIPTION
Run it only after changing an Android dependency on purpose, then review the diff. It uses an empty Gradle home, because
a warm cache hides artifacts that a fresh machine downloads. connectedDebugAndroidTest is resolved but never run: it
would start an ADB server, which takes the tablet's USB interface from a running PanelHost.
#>
param(
    [string]$GradleHome = (Join-Path ([IO.Path]::GetTempPath()) "panelos-gradle-verify-$PID")
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$metadata = Join-Path $root 'gradle\verification-metadata.xml'
$initScript = Join-Path ([IO.Path]::GetTempPath()) "panelos-aapt2-$PID.gradle.kts"
$previousHome = $env:GRADLE_USER_HOME

function Invoke-Gradle([string[]]$GradleArguments) {
    & (Join-Path $root 'gradlew.bat') -p $root --no-daemon --console=plain @GradleArguments
    if ($LASTEXITCODE -ne 0) { throw "Gradle failed with exit code $LASTEXITCODE." }
}

try {
    $env:GRADLE_USER_HOME = $GradleHome
    Invoke-Gradle @('--write-verification-metadata', 'sha256', 'testDebugUnitTest', 'compileDebugAndroidTestKotlin',
        'lintDebug', 'assembleDebug', 'assembleDebugAndroidTest', 'assembleRelease')

    # AGP only downloads the aapt2 of the machine it runs on; CI builds the same commit on Linux and on Windows.
    $aapt2 = Select-Xml -Path $metadata -XPath "//*[local-name()='component' and @group='com.android.tools.build' and @name='aapt2']" |
        ForEach-Object { $_.Node.version }
    $lines = foreach ($version in $aapt2) {
        foreach ($platform in 'linux', 'osx', 'windows') {
            "        add(c.name, `"com.android.tools.build:aapt2:${version}:${platform}@jar`")"
        }
    }
    @"
gradle.beforeProject {
    if (path == ":app") {
        val c = configurations.create("verificationAapt2") { isCanBeConsumed = false; isTransitive = false }
        dependencies.apply {
$($lines -join "`n")
        }
        tasks.register("resolveVerificationAapt2") { doLast { c.files.forEach { println(it.name) } } }
    }
}
"@ | Set-Content -LiteralPath $initScript -Encoding ascii
    Invoke-Gradle @('--write-verification-metadata', 'sha256', '--no-configuration-cache', '--init-script', $initScript,
        ':app:resolveVerificationAapt2')

    Write-Host 'Done. Review the diff of gradle/verification-metadata.xml before committing.'
}
finally {
    $env:GRADLE_USER_HOME = $previousHome
    if (Test-Path -LiteralPath $initScript) { Remove-Item -LiteralPath $initScript }
    if (-not $PSBoundParameters.ContainsKey('GradleHome') -and (Test-Path -LiteralPath $GradleHome)) {
        Remove-Item -LiteralPath $GradleHome -Recurse -Force
    }
}
