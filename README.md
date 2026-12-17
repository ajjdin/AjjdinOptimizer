# AJDIN GTA OPTIMIZER

Optimizator za FiveM / GTA V assete: **teksture, odjeća, vozila, propovi, MLO/mape i Lua skripte**.
Radi nad cijelim `resources` folderom, jednim resursom ili jednim fajlom. Napisan u C# (.NET 8) nad
CodeWalker.Core bibliotekom (isti kod koji koriste CodeWalker, grzyClothTool i Sollumz XML import).

---

## Skini gotov program
Na GitHub stranici desno → **Releases** → skini `AjdinOptimizer-v…-win-x64.zip` → raspakuj → pokreni `AjdinOptimizer.exe`.
Treba **.NET 8 Desktop Runtime** (ako ga nemaš, Windows sam ponudi link za skidanje kad pokreneš program).

## Brzi start

### Opcija A – Visual Studio 2026 / 2022
1. Otvori `AjdinOptimizer.sln`.
2. `AjdinOptimizer.App` je startup projekat (ako nije: desni klik → *Set as Startup Project*).
3. **Build → Build Solution** (Release). Prvi build skida SharpDX NuGet pakete za CodeWalker.Core.
4. F5.

### Opcija B – jedan klik
Pokreni `build.bat`. Uradiće build, publish u `dist\AjdinOptimizer\`, skinuće `texconv.exe` i pokrenuće self-test.

### Self-test (preporučeno nakon svakog builda)
`run_selftest.bat` ili u aplikaciji *O programu → Pokreni self-test*.
Pravi stvarne GTA fajlove (YTD, YDR, YMAP, YTYP, vehicles.meta, Lua) sa poznatim problemima,
optimizuje ih, ponovo učita i provjeri rezultat (44 provjere: teksture, LOD, mape, odjeća i noge, auta, mapa opterećenja, prije/poslije).

### texconv.exe (opcionalno, preporučeno)
`get_texconv.bat` skida `texconv.exe` (Microsoft DirectXTex, MIT) u `tools\`. Sa njim:
bolji kvalitet kompresije, GPU ubrzanje i podrška za **BC7**. Bez njega radi ugrađeni BC1/BC3/BC4/BC5 enkoder.

---

## Šta optimizuje

### Teksture (`.ytd` + teksture ugrađene u `.ydr/.ydd/.yft`)
Program iz **shadera** modela pročita šta je svaka tekstura (Diffuse, Normal, Spec, Detail, Dirt, Tint paleta, LUT/font)
i za svaku ulogu ima svoja pravila. Princip preseta *Bez gubitka ★*: manje memorije, isti izgled.

| Problem | Šta program radi |
|---|---|
| DXT5/DXT3 kojem se alfa ne koristi (sve 255) | → DXT1 **bit-tačno** (kopiraju se blokovi boje), pola memorije, piksel-identično |
| Jednobojna tekstura (npr. 2048 crna spec mapa) | → 4x4 iste boje |
| "Lažni 4K" (razvučena tekstura, nema detalja) | smanji se samo ako smanjena verzija, vraćena na original, daje ≥ 40 dB i nijedan dio slike ispod 35 dB |
| Svaka nova kompresija | **kontrola kvaliteta**: uporedi sa originalom; ako bi se razlika vidjela → BC7 preko texconv-a ili ostaje original |
| Normal mape | mipmape se renormalizuju (sjenčenje na daljinu ostaje isto) |
| 4K/8K teksture | smanji na limit kategorije (vozila/odjeća 2048, agresivno 1024) |
| Tekstura već ima mipmape | **mip-drop**: uzme postojeći manji mip – nula gubitka kvaliteta, bez re-enkodiranja |
| A8R8G8B8 / X8R8G8B8 | → DXT1 (bez alfe) ili DXT5 (sa alfom), 4–8x manje |
| Non-power-of-two (1000x600) | → najbliži POT (1024x512) |
| Fale mipmape | generiše pun lanac (alpha-weighted filter, bez tamnih rubova na decalima) |
| Alpha kanal | DXT5 čuva alfu (0 i 255 ostaju tačni), DXT1 čuva 1-bit prozirnost, DXT3 4-bit |
| Cut-out alpha (čipka, rupe, kosa, ograde, trava) | nove mipmape čuvaju udio vidljivih piksela (alpha coverage) - ne nestaju na daljinu |
| Asset > 16 MiB fizičke memorije | automatski smanjuje najveće teksture dok ne stane u budžet (default 15.5 MiB) |
| `script_rt_*`, tint palete, LUT/ramp teksture | **nikad se ne diraju** (script_rt mora ostati nekompresovan, palete se kvare kompresijom) |

### Geometrija / LOD (`.ydr`, `.yft`, opcionalno `.ydd`)
- **Generator LOD-ova** (QEM, Garland-Heckbert) pravi Med / Low / VLow (default 50% / 25% / 10% trokuta).
  - kolapsira samo na postojeće verteksne → UV, normale, tangente, boje i **težine kostiju ostaju originalni**
  - čuva UV šavove, otvorene rubove (klizi samo po ravnom rubu), ne pravi rupe ni prevrnute trokute
  - skinovani modeli: spaja samo verteksne koji prate istu dominantnu kost
  - stakla (`vehicle_vehglass`, `glass_breakable`) se ne diraju zbog shatter podataka
  - postavlja LOD distance po veličini objekta (props/MLO); za vozila odlučuje `vehicles.meta`
- **Vozila:** ako je `ime.yft` isti model kao `ime_hi.yft` (čest slučaj kod addon auta), `ime.yft` High se smanji na 60% (L1),
  pa se dodaju L2–L4. `_hi.yft` (L0, izbliza) ostaje netaknut.
- Ako bi LOD-ovi gurnuli asset preko 16 MiB, LOD-ovi se preskaču.
- Odjeća: LOD generacija je **isključena po defaultu** (uključi u Postavkama ako želiš testirati).

### Mape / MLO (`.ymap`, `.ytyp`)
- uklanja **duple entitete** (isti model, ista pozicija/rotacija/skala) – samo u ymapama bez LOD hijerarhije
- ograničava apsurdan `lodDist` malih objekata (r < 1 m → 150 m, r < 3 m → 250 m, r < 8 m → 400 m)
- preračunava **streaming/entity extents** kad su ogromni ili pokvareni (sa archetypima iz istog resursa)
- statistika MLO-a: sobe, portali, entiteti, entity setovi, upozorenja za MLO bez portala

### Skripte i data fajlovi (samo analiza, ništa se ne mijenja)
- `while true do` bez `Wait` (kritično), `Wait(0)` petlje sa skupim nativima
- `GetDistanceBetweenCoords` → `#(a - b)`, `GetPlayerPed(-1)` → `PlayerPedId()`, `GetHashKey` u petlji, `table.insert` u petlji, `MySQL.Sync`
- `fxmanifest.lua`: `lua54 'yes'`, star `fx_version`, `__resource.lua`
- `vehicles.meta` `lodDistances` (npr. `150 300 500 750 2000` drži najteži model na ekranu do 150 m)

### Traženje grešaka (ništa se ne preimenuje samo od sebe)
**Odjeća** (`.ydd` / `.ytd` / `.ymt`, isto pravilo kao grzyClothTool):
- model sa kožom mora biti `_r` + teksture `_whi`; bez kože `_u` + `_uni`. Miješanje = crna odjeća ili pogrešna koža.
- **noge na `lowr`**: program pogleda donji dio modela (od članka do iznad koljena) i boju teksture na tom mjestu.
  Šorc (vide se noge) sa `_u` → upozorenje + slika u izvještaju gdje se vidi koža. Trenerka/farmerke (noge pokrivene) se ne diraju.
  Kad nije siguran (npr. hulahopke boje kože) – piše "nisam siguran" i daje sliku da ti odlučiš.
- `.ymt`: traži fajl koji ne postoji, `propMask` ne odgovara `_u/_r`, broj tekstura ne odgovara
- slova tekstura bez rupa (a, b, c…), teksture bez modela, model bez teksture, više od 128 varijacija, isti broj kao `_u` i `_r`

**Auta** (`vehicles.meta`, `carcols.meta`, `carvariations.meta`, `handling.meta`, `fxmanifest.lua`):
- model u metu bez `.yft` fajla, bez `txd`, bez handlinga
- isti model u dva resursa, **isti modkit ID u različitim kitovima** (tuning se miješa), kit koji ne postoji
- meta fajl postoji, ali `fxmanifest` nema `data_file` za njega (auto se ne spawna)

### Mapa opterećenja (`ajdin_heatmap.html`)
- čita koordinate i veličinu iz svakog `.ymap` (i MLO-ova u `.ytyp`), traži koje modele/teksture učitava i koliko su teški
- crta mapu u kvadratima od 100 m: zeleno < 64 MiB, žuto 64–256 MiB, crveno > 256 MiB; klik na kvadrat = koji resursi su krivi
- igra ne treba biti upaljena; računa se samo tvoj custom sadržaj (vanilla GTA ne), pa je to procjena, ne tačna mjera iz igre

### Prije / poslije (u aplikaciji)
- svaka promijenjena tekstura: lijevo original, desno optimizovano, zoom, "razlika" (pojačano 6x) i broj u dB
- dugme **Vrati ovu teksturu** ili **Vrati cijeli fajl** ako ti se nešto ne sviđa

### Cijeli server
- isti asset u više resursa: identičan (duplo skidanje) ili **različit sadržaj** (FiveM učita samo jedan)
- memorija svakog asseta (virtualna / fizička) kao u FiveM konzoli, prije i poslije

---

## Sigurnost
- Default izlaz je **novi folder** `<ulaz>_optimized` – originali se ne diraju.
- *Prepiši originale* pravi backup u `_ajdin_backup_<datum>` prije svake izmjene.
- Svaki novi fajl se **ponovo učita CodeWalkerom** prije snimanja; ako ne prođe, ostaje original.
- Ako bi rezultat bio veći od originala (a nisu dodani LOD-ovi), ostaje original.
- Drugi prolaz nad već optimizovanim folderom ne mijenja ništa.

## Preseti
| | Sigurno | Bez gubitka ★ (default) | Agresivno |
|---|---|---|---|
| Smanjuje pravi detalj zbog budžeta | ne | ne (samo prijavi prijedlog) | da |
| Lažni 4K / jednobojne / DXT5→DXT1 | samo bit-tačno | da | da |
| Max tekstura | 2048 | 2048 | 1024 (vozilo _hi 2048) |
| Specular mape | 100% | 100% | 50% |
| Memorijski budžet | – | 15.5 MiB (prijava) | 8 MiB |
| LOD-ovi | ne | 50/25/10% | 40/18/6% |
| .yft vs _hi.yft | ne | 60% | 45% |
| Mape | samo duplikati | sve | sve |

## CLI
```
ajdinopt analyze  "C:\FXServer\server-data\resources"
ajdinopt optimize "C:\FXServer\server-data\resources\[cars]" -p balanced
ajdinopt optimize "D:\mlo\moj_mlo" --tex-map 1024 --out "D:\mlo\moj_mlo_fixed"
ajdinopt preset aggressive moje_postavke.json      (sačuvaj preset, uredi, pa: -c moje_postavke.json)
ajdinopt selftest
```
Opcije: `--inplace --tex-max <px> --tex-vehicle/--tex-clothing/--tex-map/--tex-prop <px> --budget <MiB>`
`--no-textures --no-lods --no-maps --no-scripts --no-copy --no-texconv --clothing-lods --threads <n>`

Izvještaj (`ajdin_optimizer_report.html` + `.json`), mapa (`ajdin_heatmap.html`) i slike nogu (`ajdin_previews/`) se snimaju u izlazni folder.
Opcije za greške/mapu: `--no-validate --no-heatmap`.

---

## Ograničenja (iskreno)
- Podržan je **Legacy (gen8)** format koji koristi FiveM. GTA V Enhanced (gen9) fajlovi se preskaču uz upozorenje.
- BC7 teksture bez texconv-a mogu se samo smanjiti preko postojećih mipmapa (CodeWalker ne dekodira BC7).
- `.ybn` kolizije se samo mjere, ne pojednostavljuju.
- Ymape sa `containerLods` / `PropInstanceList` se samo analiziraju (CodeWalker ih ne može sačuvati).
- Skripte se ne mijenjaju automatski – dobiješ listu linija sa preporukama.
- Provjera nogu radi za `lowr` (to je 95% slučajeva). Tetovaže na `uppr`/`hand` se zasad provjeravaju samo po imenu (_u/_r).
- Mapa opterećenja ne zna za vanilla GTA modele i streaming iz igre, pa je to procjena iz fajlova.
- WPF aplikacija se ne može buildati na Linuxu gdje je ovo pravljeno – engine i CLI su buildani i testirani, GUI je provjeren sintaksno.
- Testirano na sintetičkim GTA fajlovima napravljenim kroz CodeWalker (self-test). **Prije puštanja na live
  server uvijek probaj par optimizovanih asseta u igri** (vozilo izbliza i izdaleka, MLO iznutra).

## GitHub release (za autora)
- Svaki push na `main` GitHub sam builda program na Windowsu i pokrene self-test (tab **Actions**, zelena kvačica = OK).
- Novi release: na GitHubu **Releases → Draft a new release → tag `v1.0.1` → Publish**. Za par minuta se
  `AjdinOptimizer-v1.0.1-win-x64.zip` sam zakači na taj release.
- Ručno: `make_release.bat` napravi `AjdinOptimizer-win-x64.zip`, koji prevučeš na release.

## Licenca
MIT – vidi `LICENSE`. Korištene biblioteke: `THIRD_PARTY_NOTICES.md`.
Projekat nije povezan sa Rockstar Games, Take-Two ni Cfx.re i ne sadrži fajlove iz igre.

## Struktura
```
AjdinOptimizer.sln
src/AjdinOptimizer.Core    engine: teksture, BC enkoder, QEM simplifikator, LOD, mape, Lua, greške (odjeća/noge, auta), mapa opterećenja, prije/poslije, izvještaj, self-test
src/AjdinOptimizer.Cli     ajdinopt.exe (komandna linija)
src/AjdinOptimizer.App     WPF aplikacija (tamni "Studio" UI, drag & drop)
external/CodeWalker.Core   CodeWalker (dexyfex) – čitanje/pisanje GTA formata, licenca u CODEWALKER_LICENSE.txt
tools/                     texconv.exe (get_texconv.bat)
.github/workflows          automatski build, self-test i release na GitHubu
```
