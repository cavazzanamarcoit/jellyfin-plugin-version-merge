# Version Merge per Jellyfin

Unisce le versioni multiple dello stesso film o episodio (per esempio 1080p e 4K), anche quando i file sono in cartelle diverse. I file non vengono mai modificati: cambiano solo i collegamenti nel database di Jellyfin.

| Server | Build del plugin |
| --- | --- |
| Jellyfin 10.11.x | `x.y.z.1011` |
| Jellyfin 12.x | `x.y.z.1200` |

Jellyfin sceglie da solo la build adatta.

## Installazione

1. In Jellyfin apri **Dashboard → Plugin → Repository** e aggiungi l'indirizzo del file `manifest.json` di questo progetto:
   `https://raw.githubusercontent.com/cavazzanamarcoit/jellyfin-plugin-version-merge/main/manifest.json`
2. Apri il **Catalogo**, scegli **Version Merge** e installa.
3. Riavvia Jellyfin.
4. Se usi un altro plugin di unione, disinstallalo: due plugin insieme si disturberebbero.

## Uso

Apri **Dashboard → Plugin → Version Merge**.

- **Aggiorna anteprima** mostra cosa verrebbe unito, senza cambiare nulla.
- **Unisci ora** applica l'anteprima.
- **Separa e non unire più** annulla una singola unione e la esclude dalle successive.

Dopo l'installazione l'unione parte da sola al termine di ogni scansione della libreria e ogni notte alle 4:00. Il primo automatismo si disattiva nelle impostazioni, il secondo in **Attività pianificate**. Lì c'è anche **Separa tutte le versioni**.

Prima del primo uso conviene fare una copia della cartella dati di Jellyfin.

## Come riconosce le versioni

- **Episodi:** stessa serie, stessa stagione, stesso numero. `S01E01-E02` non viene mai unito a `S01E01`.
- **Film:** almeno un ID TMDb, TVDb o IMDb in comune e nessun ID in conflitto. I film senza ID vengono ignorati.
- Le versioni con durate troppo diverse (oltre il 25%) vengono saltate e segnalate. La soglia si può cambiare.
- Librerie diverse restano separate, salvo scelta contraria nelle impostazioni.

## Sviluppo

```powershell
dotnet build src/Jellyfin.Plugin.VersionMerge -c Release
dotnet test tests/Jellyfin.Plugin.VersionMerge.Tests
```

A ogni modifica GitHub Actions esegue anche `tests/e2e/e2e.py` su server Jellyfin veri (10.11.0 e 12.4). Per pubblicare una versione usa **Actions → Release → Run workflow**.

## Licenza

GPL-3.0, come Jellyfin.
