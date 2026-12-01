# round · Analisi del disco

Applicazione Windows Forms per esplorare lo spazio occupato da file e cartelle di un'unità Windows.

## Compilazione

Da PowerShell, nella cartella del repository:

```powershell
.\Compila.ps1
.\round.exe
```

Lo script usa il compilatore C# di .NET Framework 4, cercando prima la versione Framework64 e poi quella Framework. Genera `round.exe` nella radice; se il compilatore non è presente, installa o abilita i componenti .NET Framework appropriati prima di riprovare.

## Utilizzo

1. Seleziona un'unità e premi **Analizza unità**.
2. Esplora la gerarchia di cartelle e file e ordina la colonna **Su disco** per individuare gli elementi più grandi.
3. Premi Ctrl+F per cercare per nome nell'intera unità analizzata. La ricerca mostra fino ai 1000 risultati più grandi; Esc cancella la ricerca.
4. Fai doppio clic su un risultato per aprire la cartella o selezionare il file in Esplora file. Usa **Interrompi** per annullare una scansione in corso.

## Interpretazione dei risultati

La scansione cerca di misurare lo spazio allocato sul disco, non soltanto la dimensione logica dei file. Il codice tenta di deduplicare gli hard link tramite identificatori dei file e usa modalità alternative quando il sistema non supporta l'enumerazione preferita. Reparse point ed errori di accesso possono lasciare elementi esclusi: non interpretare il risultato come un inventario completo garantito.

## Sorgenti

- `src/Scanner.cs`: enumerazione e misurazione dei file.
- `src/MainWindow.cs`: interfaccia, navigazione e ricerca.
- `src/Chart.cs`: grafico delle dimensioni.

Le istruzioni sono ricavate dal codice e dallo script di compilazione; la compilazione e la scansione su Windows non sono state rieseguite per questa modifica.
