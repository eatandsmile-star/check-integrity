# Verifica integrità cartelle

App Windows (x64) che confronta ricorsivamente una cartella **Origine** con una **Copia** (per esempio un backup) calcolando l'SHA-256 di ogni file, e ricostruisce in una terza cartella un insieme sano dei file.

## Funzionalità
- **Verifica**: ogni file risulta Integro, Diverso, Mancante, Extra, Danneggiato o Non leggibile.
- **Corruzione silenziosa**: un file con stessa dimensione e data ma contenuto diverso viene segnalato come Danneggiato.
- **Ripristino** in una cartella di output, con la stessa struttura di cartelle: copia o sposta i file recuperabili, sceglie la versione buona con i controlli interni del formato (PNG, ZIP/Office, 7z/RAR) e verifica ogni copia con l'hash. Origine e Copia non vengono mai scritte.
- **Deduplicazione** dell'output con regole (il più recente, il più vecchio, il percorso più corto) e dimensione minima.
- **Esportazione CSV** completa o filtrata per stato, errori, file lasciati indietro o duplicati.
- Pausa, annullamento e ordinamento dei risultati per colonna.

Requisiti: Windows 10/11 x64. Per compilare serve l'SDK .NET 11; l'eseguibile pubblicato non richiede .NET installato.

## Uso
1. Compila (vedi [Build](#build)) e avvia `publish\VerificaIntegrita.exe`.
2. Scegli Origine e Copia, poi premi **Avvia verifica**. **Pausa**/**Riprendi** sospende la verifica (il file in corso viene completato), **Annulla** la interrompe.
   A verifica finita, clic sull'intestazione di una colonna per ordinare (secondo clic: ordine inverso).
3. **Esporta CSV...** salva i risultati (separatore `;`, UTF-8: si apre direttamente in Excel). Il menu accanto sceglie cosa esportare: completo, tutti tranne gli integri, un singolo stato, solo le righe con errori, i file lasciati indietro o i duplicati non copiati dal ripristino.

## Stati
| Stato | Significato |
|---|---|
| Integro | presente in entrambe, contenuto identico |
| Diverso | presente in entrambe, contenuto diverso |
| Mancante | presente solo in Origine |
| Extra | presente solo in Copia |
| Non leggibile | file o cartella impossibile da aprire (accesso negato, file in uso) |
| Danneggiato | file aperto ma errore di lettura (settore danneggiato, errore CRC), **oppure** stessa dimensione e stessa data di modifica (±2 s) ma hash diverso: corruzione silenziosa |

## Ripristino (cartella Output, facoltativa)
Se indichi una cartella Output (separata da Origine e Copia), dopo la verifica il programma vi ricostruisce i file recuperabili.
Non scrive mai in Origine o Copia. Con **Sposta** rimuove i file dalle sorgenti, ma solo dopo aver verificato l'hash della copia nell'output.
Non sovrascrive file già presenti nell'output.

| Stato | Cosa finisce nell'output |
|---|---|
| Integro | la versione dell'Origine (con Sposta, quella nella Copia resta) |
| Mancante / Extra | l'unica versione esistente |
| Diverso | entrambe: la più vecchia col nome originale, la più recente come `nome_newer.ext` |
| Danneggiato / Non leggibile da un solo lato | la versione leggibile |
| Corruzione silenziosa | la versione che supera i controlli interni del formato: PNG (CRC dei blocchi), ZIP/DOCX/XLSX/ODT (CRC dei file interni), 7z/RAR (test di 7-Zip, se installato) |

**Non copiare i duplicati**: di più file con contenuto identico (anche tra Origine e Copia, per esempio un file spostato o rinominato) nell'output ne finisce uno solo, scelto con la regola: *il più recente* (predefinita), *il più vecchio* o *il percorso più corto*. Gli altri risultano "Non copiato: duplicato di …". Sotto la dimensione minima i file vengono copiati comunque; i file vuoti non contano mai come duplicati. Se il file scelto non si riesce a copiare, si prende il successivo del gruppo. Con **Sposta**, i duplicati non copiati restano nelle sorgenti: il loro contenuto è già nell'output, quindi li puoi cancellare.

Restano indietro, senza essere toccati, i file illeggibili in entrambe le cartelle e quelli con corruzione silenziosa in formati senza controlli interni (JPG, TXT, PDF...) o in cui la verifica non distingue le due versioni. La colonna **Ripristino** (anche nel CSV) dice cosa è successo a ogni file.

Note:
- I nomi sono confrontati senza distinguere maiuscole/minuscole, come fa Windows.
- File nascosti e di sistema sono inclusi.
- Le cartelle collegate (junction / link simbolici) non vengono attraversate.
- Origine e Copia non possono coincidere né essere una dentro l'altra.
- Se una cartella non è leggibile, i file che contiene compaiono come Mancanti o Extra dall'altra parte.

## Build
```
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o publish
```
Autotest: `publish\VerificaIntegrita.exe --self-test` (exit code 0 = OK).
