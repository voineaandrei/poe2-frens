# PoE2 Frens — agent

Aplicație Windows care stă în tray și ține la zi personajele tale de Path of Exile 2 pe site-ul grupului de prieteni.

- Se loghează pe pathofexile2.com într-o fereastră proprie (WebView2). Sesiunea și cookie-urile rămân doar pe PC-ul tău.
- Citește personajele și echipamentul cât timp joci (la fiecare 10 minute) și o dată după ce închizi jocul.
- Trimite doar ce s-a schimbat la serverul grupului, prin rețeaua privată Tailscale.

## Instalare

1. Instalează [Tailscale](https://tailscale.com/download) și acceptă invitația de share primită de la cel care ține serverul.
2. Descarcă `Poe2Frens-<versiune>-win-x64.zip` din [Releases](../../releases), dezarhivează și pornește `Poe2Frens.exe`.
   Nu trebuie instalat .NET. Dacă Windows SmartScreen avertizează: „More info” → „Run anyway”.
3. Loghează-te pe Path of Exile 2 în fereastra care se deschide.

Atât. Agentul găsește singur serverul prin Tailscale, iar serverul te recunoaște după contul tău Tailscale.
Pornește odată cu Windows (se poate opri din meniul din tray).

Datele agentului stau în `%LOCALAPPDATA%\Poe2Frens` (setări, loguri, snapshot-uri locale).

## Loguri

Logul e în `%LOCALAPPDATA%\Poe2Frens\logs`, câte un fișier pe zi, păstrat 14 zile. Token-urile nu apar în el.

Dacă ceva nu merge, din meniul din tray: **Trimite logurile la server**. Se trimit doar ultimele 3 zile de log,
fără token-uri, fără numele contului Windows și fără cookie-uri sau alte fișiere. Adminul serverului poate cere
și el logurile; atunci agentul le trimite singur la următoarea sincronizare.

## Build

```powershell
.\publish.ps1
```

Rezultatul e `publish\Poe2Frens-<versiune>-win-x64.zip`. Versiunea se schimbă în `Poe2Frens.Agent/Poe2Frens.Agent.csproj`.
