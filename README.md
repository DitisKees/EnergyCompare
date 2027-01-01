# EnergyCompare

Lokale energiecontractvergelijker voor Nederland, gebaseerd op **werkelijke** afname, teruglevering en gasverbruik uit P1-monitor. Simuleer een nieuw aanbod met historische verbruiks- én marktprijzen in plaats van alleen een jaartotaal. Geen Home Assistant, geen cloudaccount, geen aparte databasecontainer.

## Functionaliteit

- Laatste 12 afgesloten maanden en meerdere afzonderlijke kalenderjaren vergelijken.
- Vaste stroomtarieven (enkel/dubbel), dynamische uur- en kwartiertarieven, vast en dynamisch gas. Verschillende stroom- en gasleveranciers combineren.
- Contract toevoegen, wijzigen, dupliceren, verwijderen, en een referentiecontract markeren; leveranciersnamen en generieke tariefprofielen als invulhulp (geen live offertes).
- Afzonderlijke kosten voor afname, teruglevering, eventuele staffels, leveranciersopslagen, vaste kosten, netbeheer, belastingen, belastingvermindering en bonus.
- Reproduceerbaar belastingjaar, 2026-saldering en gescheiden afname/teruglevering vanaf 2027; scenarioanalyse van gas- en stroommarktprijzen.
- Vergelijking per maand, verbruiksgrafiek en CSV-export.
- P1-monitor via server-side REST; historische kale prijzen via EnergyZero, elektriciteitsalternatief ENTSO-E en CSV. SQLite bewaart geïmporteerde data en contracten permanent.
- Zomer-/wintertijd via UTC-tijdvakken, gecontroleerde datadekking, expliciete schattingen voor kwartier- of dubbeltariefdata, geen onvolledige vergelijking als definitief bedrag.
- Optionele dagelijkse synchronisatie van de laatste acht afgesloten dagen.

## Installatie op OMV / Docker Compose

Na merge naar `main` wordt een multiarch-image (linux/amd64 en linux/arm64) gepubliceerd op GHCR. De eerste publicatie heeft mogelijk een handmatige instelling van package visibility op **Public** nodig.

1. Maak in Arcane of op de OMV-server een nieuw Compose-project en kopieer `compose.yaml`.
2. Vervang `P1Monitor__BaseUrl` door het IP-adres of DNS-adres van de P1-monitor, bijvoorbeeld `http://192.168.1.100`. Het adres kan ook in de webinterface worden ingesteld. IP-adres is vaak betrouwbaarder dan mDNS in een Docker-bridge.
3. Pas desgewenst hostpoort 8086 aan. Stel indien nodig de host-IP-binding in, bijvoorbeeld `192.168.1.10:8086:8080`. Stel géén router-portforward in.
4. Start de container:

   ```sh
   docker compose pull
   docker compose up -d
   docker compose logs -f energycompare
   ```

5. Open `http://<OMV-IP>:8086` en kies **Instellingen**. Sla P1-monitor, het gewenste belastingjaar en de jaarlijkse netbeheerkosten voor elektriciteit en gas (incl. btw) op. Er is bewust geen standaardbedrag voor netbeheer; dit is afhankelijk van de eigen aansluiting.
6. Kies **Gegevens**, selecteer laatste 12 maanden of maximaal 3 jaar, en start de import van beide bronnen. De import verloopt op de achtergrond; je kunt contracten intussen invoeren. Historische prijsimport kan meerdere minuten tot langer duren afhankelijk van API-dekking en limieten.
7. Voeg in **Contracten** je huidige contract toe, markeer het als referentie, en voeg de andere offertes toe. Kies in **Vergelijken** één of meerdere periodes en hetzelfde contract-/belastingjaar (standaard het huidige beschikbare jaar).
8. Controleer kwaliteitsmeldingen. Kleine gaten worden uit meetdata hersteld of expliciet geschat. Niet-herstelbare meetgaten, te grote afwijkingen of ontbrekende vereiste prijzen blokkeren het totaalbedrag. Vergelijk met en zonder bonus en varieer de marktprijs waar gewenst.

De backend moet de LAN-P1-monitor kunnen bereiken. Voor prijsimport is uitgaand HTTPS nodig naar EnergyZero en eventueel ENTSO-E. De browser heeft geen directe verbinding met deze bronnen en verstuurt geen meetgegevens naar de prijsdiensten. De UI gebruikt lokaal geserveerde Bootstrap/Chart.js-bestanden.

**Beveiliging:** uitsluitend voor vertrouwd LAN; de applicatie biedt geen login, multi-user of internetpublicatie. Gebruik firewall/VLAN of bind de poort aan een LAN-adres. Schrijfacties vereisen een custom same-origin request-header. De container draait zonder root, zonder extra Linux-capabilities en zonder nieuwe privileges.

### Zelf bouwen

```sh
git clone https://github.com/DitisKees/EnergyCompare.git
cd EnergyCompare
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

Voor een tijdelijke lokale build zonder Docker is .NET 11 vereist. De CSS en Chart.js worden in Docker uit vastgelegde npm-versies gekopieerd; voor een ontwikkelomgeving met Node.js:

```sh
npm install --ignore-scripts --no-save bootstrap@5.3.8 chart.js@4.5.1
mkdir -p src/EnergyCompare/wwwroot/vendor
cp node_modules/bootstrap/dist/css/bootstrap.min.css src/EnergyCompare/wwwroot/vendor/
cp node_modules/chart.js/dist/chart.umd.js src/EnergyCompare/wwwroot/vendor/ || cp node_modules/chart.js/dist/chart.umd.min.js src/EnergyCompare/wwwroot/vendor/chart.umd.js
dotnet run --project src/EnergyCompare
dotnet test tests/EnergyCompare.Tests/EnergyCompare.Tests.csproj
```

### Data behouden / back-up

Het named volume `energycompare-data` bevat de SQLite-database en eventuele SQLite WAL-bestanden. Stop de container éénmalig voor een consistante bestandsback-up, of gebruik SQLite's online backup API vanuit een geschikt beheerprogramma. Verwijder het volume niet bij een upgrade. `docker compose down` behoudt het volume; `docker compose down -v` verwijdert het. Deze initiële versie initialiseert een nieuwe SQLite-database automatisch; latere schemawijzigingen horen via migraties te worden beheerd.

## Bronnen en meetresolutie

### P1-monitor

REST API: `/api/v1/powergas/hour`, `minute`, `day`, `month` met `json=object&round=off&limit=...`. De app richt zich op de schema's met `CONSUMPTION_DELTA_KWH`, `PRODUCTION_DELTA_KWH`, `CONSUMPTION_GAS_DELTA_M3`, optionele hoge/lage meterstanden en `TIMESTAMP_UTC` (Unix seconden).

Standaard bewaartijd volgens [P1-monitor FAQ](https://www.p1-monitor.nl/blog/2021/12/03/p1-monitor-faq/): 31 dagen minuutdata, 1096 dagen uurdata, dag-/maandtotalen onbeperkt. Retentie en eventuele serverlimiet kunnen afwijken. De importer leest de benodigde recente records op basis van deze bewaartermijnen en valideert de gevraagde periode. Een installatie kan minder records teruggeven; de app markeert dan gaten in plaats van nulverbruik aan te nemen.

De uurgegevens vormen de bron voor kostentoerekening. Start-of-interval is standaard. De instelling voor eindtijdstempels mag alleen aangepast worden als het lokale API-gedrag dat vereist; wis eerst de meetcache. UTC is belangrijk bij de herhaalde wintertijd-uren. Negatieve meterreset-delta's worden overgeslagen. Geldige complete minuutreeksen worden op kwartiergrenzen geaggregeerd en tegen het uurtotaal gereconcilieerd. Anders wordt het uurtotaal gelijkmatig verdeeld over vier kwartieren.

#### Kleine meetgaten

- Ontbrekende uurrecords worden eerst hersteld uit volledige minuutmetingen (60 aaneengesloten minuten, inclusief gas). Deze uren zijn gemeten, niet geschat.
- Daarna worden kleine gaten aangevuld: maximaal 3 aaneengesloten uren, met een totaalbudget van 0,5% van de periode (minimaal 3, maximaal 48 uur). Bij een groter totaal tekort wordt niet geïnterpoleerd. Gemeten minuten kunnen ook grotere gaten herstellen.
- Vervolgens worden de al opgeslagen cumulatieve meterstanden vóór en na een meetgat gebruikt. Afname (normaal/dal), teruglevering (beide registers) en gas worden apart gecontroleerd. De stand van het eerstvolgende uur dekt volgens P1-monitor's delta-conventie ook dat uur; bekende verbruikswaarden (inclusief herstelde minuten) worden daarom afgetrokken. Als de eerstvolgende delta het gehele registerverschil bevat, wordt het nog onbekende volume gelijkmatig over de ontbrekende uren en dat uur verdeeld, tenzij complete minuutmetingen de verdeling aantonen. Zo wordt een inhaaldelta niet dubbel geteld. Normale aansluitende uurdeltas worden behouden; de totale normaal-/dalafname wordt waar mogelijk gereconstrueerd. De tijdverdeling kan geschat zijn, ook als het totale volume uit standen bekend is. Bij een reset, ontbrekende registers, tegenstrijdige of onredelijk grote verschillen valt de betreffende energiestroom terug op een andere bron.
- Daarna worden onafhankelijke dagtotalen en, indien de volledige kalendermaand in de periode ligt, maandtotalen gebruikt. Alleen nog onbekende waarden krijgen het positieve restverschil tussen het totaal en de gemeten of al uit een betere bron afgeleide uren. Een toepasselijk totaal moet alle gaten in zijn bereik omvatten. Onredelijke of materieel negatieve restverschillen worden niet gebruikt.
- Als laatste wordt lineair geïnterpoleerd tussen de twee aangrenzende gemeten uren. Aan een perioderand wordt zonder bruikbare meterstanden of onafhankelijk totaal niet eenzijdig geëxtrapoleerd. Een reeds gecachet uur direct vóór de periode kan als meterstandanker dienen, zonder zijn verbruik mee te tellen.
- De vergelijking gebruikt gereconstrueerde en eventueel gecorrigeerde uurwaarden uitsluitend tijdens het rekenen, zonder de historische database of P1-monitor te wijzigen. Er worden geen fictieve minuutmetingen of cumulatieve meterstanden opgeslagen.
- Dag-/maandtotalen worden na het herstel gecontroleerd. De gebruikelijke tolerantie per afzonderlijk totaal is max. 0,02 eenheid of 0,2%. Afwijkende totalen blijven zichtbaar; de som van de absolute afwijkingen per energiestroom wordt apart voor alle dagen en alle maanden vergeleken met 1% van het periodetotaal (minimaal 0,1 kWh of m³). Binnen deze limiet blijft de vergelijking beschikbaar met waarschuwing; gemeten uurwaarden worden niet geschaald. Grotere afwijkingen blijven blokkerend.
- Het dashboard toont oorspronkelijke meetdekking, aanvulling per bron, eventueel gecorrigeerde aansluitende uren, hoeveelheden met gereconstrueerde (mogelijk geschatte) tijdverdeling en resterende afwijkingen. Ontbrekende prijsdata worden nooit geïnterpoleerd.

Afname en teruglevering zijn afzonderlijke netto netstromen; eigen direct verbruikte zonnestroom is niet belast/betaald als netafname. Het laadverbruik van de elektrische auto is onderdeel van de gemeten afname; apart laadprofiel of optimalisatie is niet geïmplementeerd.

### Prijzen

- [EnergyZero publieke prijs-API](https://docs.api.energyzero.nl/docs/api/swagger/public/energy-market-service-get-prices/): kale (`base`) stroom- en gasprijzen, lokaal gecachet. De app vraagt de kwartiermarkt vanaf 1 oktober 2025 en uurprijzen vóór die datum. Een uurprijscontract gebruikt de beschikbare uurprijs, anders het rekenkundig gemiddelde van vier kwartierprijzen. Een kwartiercontract vereist na de markttransitie kwartierprijzen; oudere perioden gebruiken de historische uurmarktprijs.
- [ENTSO-E Transparency Platform](https://transparency.entsoe.eu/): optionele token-gebaseerde elektriciteitsbron (documenttype A44, NL bidding zone). EUR/MWh wordt omgezet naar EUR/kWh; gas blijft EnergyZero. Kies de prijsbron in Instellingen.
- CSV-fallback: vier kolommen met header `kind;start;end;price`. Type `Electricity` of `Gas`; ISO 8601 inclusief offset/UTC, einde exclusief, kale prijzen EUR/kWh of EUR/m³. Stroominterval 15 of 60 minuten, gasdag 06:00–06:00 Nederlandse tijd inclusief DST. CSV kan eerdere API-prijzen op dezelfde sleutels overschrijven.

Voor historische API-dekking worden geen garanties gegeven; controleer de importstatus en gebruik CSV als een bron een periode niet aanbiedt. API-requests bevatten uitsluitend datum, producttype en eventueel ENTSO-E-token.

## Rekenmodel en aannames

Een vergelijkingsperiode is een **historisch profiel**, niet een voorspelling of reconstructie van een eerdere factuur. Het geselecteerde belastingjaar geldt voor de gehele simulatieperiode. Om huidig en nieuw aanbod eerlijk te vergelijken, voer beide in met hun actuele offertevoorwaarden en selecteer hetzelfde belastingjaar. Gebruik 2026-regels als afzonderlijk historisch scenario.

- Vaste tarieven kunnen ingevoerd worden inclusief btw én energiebelasting, inclusief btw maar exclusief belasting, of volledig exclusief. De belastingcomponent van het offertejaar wordt bij all-in terugberekend (eerste huishoudelijke schijf) en het gekozen scenariotarief wordt opnieuw toegepast. Dynamische inkoopopslagen zijn exclusief btw/belasting. Gebruik geen all-in prijzen als marktprijs.
- Gas wordt afgerekend per historische gasdag vanaf 06:00. De P1-uurtotalen kunnen gasmetervertraging bevatten.
- Dynamische afname = (kale marktprijs + opslag) × gemeten hoeveelheid × (1 + btw). Terugleververgoeding = vast ontvangen bedrag of (marktprijs − verkoopopslag) × ingestelde factor. Ook negatieve prijzen worden doorgerekend.
- Normaal/dal wordt indien beschikbaar afgeleid uit de hoge/lage cumulatieve meterstanden, alleen als de verschillen overeenkomen met het uurtotaal. Bij ontbrekende registers wordt 23–07 uur/weekend gebruikt als expliciet gemarkeerde schatting. Feestdagen/regioafwijkingen zijn niet in het schattingsschema opgenomen.
- Terugleverkosten: per kWh, vast jaarlijks bedrag en/of staffels. Voor staffels geldt de hoogste passende ondergrens van jaarlijks herleid gemeten teruglevering; het staffelbedrag is totaal, niet cumulatief. Vul alleen componenten in die je daadwerkelijk betaalt.
- Vaste maandbedragen × 12, jaarlijkse netbeheerkosten en vaste kosten/vergoedingen worden naar kalenderjaarlengte toegerekend. De bonus is een eenmalige volledige korting, indien ingeschakeld. Voer een gezamenlijke bonus slechts één keer in; controleer gecombineerde contracten op geldigheid van die bonus.
- Voor 2026 wordt de energiebelasting op jaarlijkse netto afname berekend. Vast: commerciële netting kan worden ingeschakeld, met proportioneel of hoog/laag-eerst salderen, overschot ontvangt terugleververgoeding. Dynamisch: intervalprijzen en jaarlijkse belastingnetting; eventuele verder afwijkende commerciële contractregels moeten gecontroleerd worden. In 2027 is wettelijke saldering uitgeschakeld. De applicatie valideert niet juridisch of de door jou ingevoerde terugleververgoeding alle wettelijke voorwaarden voldoet.
- De elektriciteits- en gasbelasting wordt progressief berekend met de huishoudelijke schijftarieven. Alle weergegeven kosten zijn incl. btw; vaste leveringskosten/netbeheer/terugleverkosten en bonussen zijn ingevoerde uiteindelijke brutobedragen. De belastingvermindering is apart zichtbaar.
- Jaarafrekeningcomponenten worden naar maand (verbruik of dagen) toegerekend voor de grafiek. De maandgrafiek is geen reconstructie van leveranciersfacturen. Het totaal is de som van maandcomponenten, zonder tussentijds afronden.
- Een negatieve terugleververgoeding is een kostenpost; gebruikers mogen ook negatieve marktprijzen zien. Scenario's passen alleen de kale marktprijzen aan.
- Alle contractgegevens en prijzen blijven lokaal. De historische simulatie omvat geen toekomstige tariefwijzigingen, inflatie, wijzigingen in energiegebruik of exact moment van voorschotbetalingen.

### Belastingtarieven

De initiële database bevat de standaard tarieven (excl. btw) voor 2026 en 2027, op basis van [Eindejaarsbericht Financiën 2027, tabellen 7 en 8](https://open.overheid.nl/overheid/openbaarmakingen/api/v0/attachment/069a9693-c0ec-4c94-ac6e-249532632171) en [Staatscourant 2026, 41510](https://zoek.officielebekendmakingen.nl/stcrt-2026-41510.html). Zie ook [Rijksoverheid: einde salderingsregeling](https://www.rijksoverheid.nl/themas/klimaat-milieu-en-natuur/energie-thuis/salderingsregeling). De gebruiker kan belastingjaren aanvullen en waarden corrigeren; updates worden niet stilzwijgend overschreven.

| Regeling | 2026 | 2027 |
|---|---:|---:|
| Elektriciteit eerste 10.000 kWh | € 0,09161 | € 0,08802 |
| Gas eerste 170.000 m³ | € 0,60066 | € 0,61628 |
| Jaarlijkse belastingvermindering | € 519,80 | € 519,58 |
| Btw | 21% | 21% |
| Wettelijke saldering | Ja | Nee |

## Architectuur en tests

ASP.NET Core 11 / Razor Pages, EF Core 11 met SQLite, lokale Bootstrap en Chart.js. Eén webproces inclusief achtergrondimportworker. De importwachtrij, resultaten van imports en configuratie blijven in SQLite. De rekenmodule staat los van HTTP en database. CI voert xUnit unit-/integratietests en een echte container-smoketest uit. Na een geslaagde rekentest publiceert GitHub Actions de amd64/arm64 image bij een push naar main.

Belangrijkste tests: vaste/all-in tarieven, salderen, terugleverstaffels, negatieve prijzen, kwartierdistributie, marktprijsscenario's, gasdag, zomertijd/wintertijd, ontbrekende data, CSV/API-schema's en SQLite upserts.

**Eerste inzet:** de P1-monitor-adapter is gebaseerd op openbaar gedocumenteerde API-schema's. Controleer bij de eerste live import op P1-monitor 4.2.0 dat datumgrenzen en uur-/dag-/maandtotalen overeenkomen met je eigen dashboard.
