# EasyWebhook

Jellyfin-Plugin (ab Jellyfin 12) für gruppierte Discord-Benachrichtigungen:

- **Neue Serie** → Cover, Handlung, Bewertung, Genre, Anzahl Staffeln/Folgen
- **Neue Staffel** → nur Cover + „Serie: Staffel N wurde ergänzt“
- **Einzelne Folgen** → eine gesammelte Nachricht pro Serie
- Serie, Nummer und Titel neuer Folgen werden erst kurz vor dem Senden gelesen, weil Jellyfin 12 sie nachträgt
- Neuzugänge werden gesammelt und erst nach einer einstellbaren Ruhezeit gesendet (Standard 120 s)

## Installation

Dashboard → Plugins → Repositories → Hinzufügen:

```
https://raw.githubusercontent.com/Easywipe91/EasyWebhook/main/manifest.json
```

Danach im Katalog „EasyWebhook“ installieren, Jellyfin neu starten, unter Plugins → EasyWebhook die Webhook-URL eintragen.

## Release

Für ein Release die Zahl in `VERSION` erhöhen und auf `main` pushen. GitHub Actions baut die ZIP, legt das Release an und trägt es in `manifest.json` ein.
