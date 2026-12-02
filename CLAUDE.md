# PoE2 Frens — agent (repo PUBLIC)

Aplicație Windows de tray (C# .NET 10, WinForms + WebView2). Citește personajele de PoE2 ale userului și le trimite
la serverul grupului, prin Tailscale. Serverul și site-ul sunt în repo-ul privat `poe2-frens-server`, clonat de obicei
lângă acesta, în `../server`.

## Reguli de securitate (repo public)

- **Nu intră în repo:** IP-uri reale (inclusiv 100.x Tailscale), nume de tailnet sau de aparate, token-uri, cookie-uri,
  email-uri, căi locale cu numele userului, conturi PoE. În docs și comentarii folosește exemple generice (`100.x.y.z`).
- **Înainte de orice commit și push:** verifică diff-ul pentru datele de mai sus. Fă commit și push doar când userul cere.
- **Fără imagini sau alte asset-uri GGG** (de ex. panoul de echipament) în acest repo; ele stau doar în repo-ul privat al serverului.
- Sesiunea PoE (`Authorization: Bearer`, `__POESESSION`) rămâne doar pe PC-ul userului. Nu se trimite la server
  și nu apare în log (vezi `Log.cs`, `Redact`).

## Cum citim datele

- `https://pathofexile2.com/internal-api/my-account/characters?realm=poe2` și `.../character/<id>?realm=poe2` întorc
  personajele și echipamentul, cu sesiunea userului. Nu întorc passive-uri sau skill-uri.
- API-ul OAuth oficial nu acceptă aplicații noi momentan. Endpoint-urile interne nu sunt documentate, deci interogăm rar.
- Regulile GGG pentru aplicații: nimic nu interacționează cu jocul sau cu fișierele lui; overlay-urile și citirea
  ecranului, clipboard-ului sau logurilor se fac doar la o apăsare manuală de tastă.

## Build și rulare

```powershell
cd Poe2Frens.Agent; dotnet build
.\publish.ps1        # zip-ul pentru Releases
```

Datele agentului stau în `%LOCALAPPDATA%\Poe2Frens` (config.json, loguri, snapshot-uri).

## Stil

- Textele pentru utilizator (tray, mesaje) și comentariile sunt în română; README-ul la fel.
- Cod simplu și direct; fără dependențe noi fără motiv.

## Lucrul pe GitHub: totul trece prin review

Proprietarul proiectului e `voineaandrei`. Doar el aduce cod pe `main`, după ce îl verifică.
Afli cine ești cu `gh api user --jq .login`.

Dacă nu ești `voineaandrei` (colaborator):
- Nu face niciodată push pe `main`, nu face merge la pull request-uri și nu folosi force-push pe branch-uri care nu sunt ale tale.
- Lucrează pe un branch nou, pornit din `main`-ul la zi: `<numele-tău>/<subiect>`, de ex. `mihai/top-items`.
- Commit-uri mici, cu mesaje clare. Înainte de push, verifică diff-ul (regulile de securitate de mai sus).
- Urcă branch-ul și deschide un pull request spre `main` (`gh pr create`). În descriere scrie ce face, de ce și cum ai testat.
- Dacă `main` s-a mișcat între timp, adu-l în branch-ul tău (rebase sau merge), nu rescrie istoricul de pe `main`.
- După review, `voineaandrei` face merge sau cere modificări; le faci pe același branch.

Proprietarul poate lucra direct pe `main`.
