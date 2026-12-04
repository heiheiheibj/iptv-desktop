Add-Type -AssemblyName System.Speech
$s = New-Object System.Speech.Synthesis.SpeechSynthesizer
$s.SetOutputToWaveFile('d:\iptv\tools\LiveCaptionE2EProbe\e2e_en.wav')
$en = $s.GetInstalledVoices() | Where-Object { $_.VoiceInfo.Culture.Name -like 'en*' } | Select-Object -First 1
if ($en) { $s.SelectVoice($en.VoiceInfo.Name) }
$s.Rate = -1
$s.Speak('Good evening. The weather in Tokyo today is sunny with a temperature of twenty five degrees. A new railway station opened downtown and many passengers are already using it.')
$s.Dispose()
$f = Get-Item 'd:\iptv\tools\LiveCaptionE2EProbe\e2e_en.wav'
Write-Host ("TTS OK: " + $f.Length + " bytes")
