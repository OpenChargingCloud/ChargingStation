/**
 * The Meters page drawn, in a document of happy-dom, against a stand-in
 * station: a tab for each EVSE's meter; a save in one tab says how that
 * meter is read - where, whom it is believed to be, whom the station is to it
 * to read and to write - and leaves the others; and the Modbus client asks a
 * read and a write as the page says it will, shows what came back down to
 * the registers, and writes only for somebody who may. What a meter is read
 * for and how long its reading counts are saved with the rest, and what it
 * read is shown while that reading counts.
 *
 * Run with `npm test`.
 */

import { asked, change, field, open, refused, submit, type, until, type Asked } from '../../test/station.ts';

import { strict as assert }  from 'node:assert';
import { describe, it }      from 'node:test';

import type { MeterLink, MeterStates, MetersConfiguration, MeterUpdate, MeterValuesConfiguration, MeterValuesUpdate, ModbusAsk, ModbusQueryAsk } from '../api/client.ts';

const { metersPage, registerValues } = await import('./meters.ts');
const { unsaved }                    = await import('@node/unsaved');


let held: MetersConfiguration;

/** How the meters stand, where a test says it; else the stand-in's own. */
let heldStates: MeterStates | null = null;

/** What the owner of a transaction is told while it runs, as the stand-in station holds it. */
let heldValues: MeterValuesConfiguration;

function someValues(): MeterValuesConfiguration {
    return {
        interval:     0,
        measurands:   [ 'Energy.Active.Import.Register' ],
        publicKey:    'OncePerTransaction',
        publicKeyChoices: [ 'Never', 'OncePerTransaction', 'EveryMeterValue' ],
        supported:    [ 'Energy.Active.Import.Register', 'Energy.Active.Export.Register', 'Power.Active.Import', 'Current.Import', 'Voltage', 'Frequency' ],
        maxInterval:  86400
    };
}

function aMeter(EVSE: number, Label: string, Host: string | null): MeterLink {
    return {
        evse:        EVSE,
        label:       Label,
        read:        Host !== null,
        host:        Host,
        port:        Host === null ? null : 802,
        unit:        Host === null ? null : 1,
        server:      Host === null ? null : `${Host}:802`,
        identities:  { read: null, write: null },
        tariffText:  null,
        evseId:      null,
        purpose:     'other',
        readingTimeout:  null,
        heldTo:      null,
        judgement:   null,
        known:       null
    };
}

function aStation(): MetersConfiguration {
    return {
        meters:      [ aMeter(1, 'A', '10.0.0.5'), aMeter(2, 'B', null) ],
        identities:  [ { id: 'aaaaaaaaaaaaaaaa', label: 'Meter reader', role: 'ReadOnlySunSpec',    subject: 'CN=Reader' },
                       { id: 'bbbbbbbbbbbbbbbb', label: 'Meter writer', role: 'GridServiceSunSpec', subject: 'CN=Writer' } ],
        usage:       'meter',
        defaults:    { port: 802, unit: 1, readingTimeout: 8 },
        running:     true,
        file:        'chargingstation.json'
    };
}

const meterOf = (EVSE: number) => held.meters.find(meter => meter.evse === EVSE)!;

function station({ method, path, body }: Asked): unknown {

    if (path === '/configuration/meters' && method === 'PUT') {
        const update = body as MeterUpdate;
        if (update.host === 'nowhere.invalid')
            return refused(400, "'meters.host' is 'nowhere.invalid', which is no host a meter can be reached at.");
        // MetersConfiguration.cs: a blank host reads it nowhere; 802 and 1 where nothing is said.
        const changed: MeterLink = update.host.trim() === ''
                                       ? aMeter(update.evse, meterOf(update.evse).label, null)
                                       : { ...meterOf(update.evse), read: true, host: update.host.trim(), port: update.port ?? 802, unit: update.unit ?? 1,
                                           identities: update.identities, tariffText: update.tariffText, evseId: update.evseId,
                                           // ChargingStation.Configuration.cs: what is left out stays.
                                           purpose:        update.purpose ?? meterOf(update.evse).purpose,
                                           readingTimeout: update.readingTimeout === undefined ? meterOf(update.evse).readingTimeout : update.readingTimeout,
                                           heldTo: update.certificateFingerprint
                                                       ? { certificate: update.certificateFingerprint, root: null, certificates: [ update.certificateFingerprint ], roots: [],
                                                           onMismatch: 'refuse', trustOnFirstUse: null }
                                                       : null };
        held = { ...held, meters: held.meters.map(meter => meter.evse === update.evse ? changed : meter) };
        return held;
    }

    if (path === '/configuration/meters')
        return held;

    if (path === '/configuration/meterValues' && method === 'PUT') {
        const update = body as MeterValuesUpdate;
        // MeterValuesConfiguration.cs: 0 to 86400 seconds.
        if ((update.interval ?? 0) > 86400)
            return refused(400, `'interval' is ${update.interval}, which is more than 86400 seconds.`);
        heldValues = { ...heldValues, interval: update.interval ?? heldValues.interval, measurands: update.measurands ?? heldValues.measurands,
                       publicKey: update.publicKey ?? heldValues.publicKey };
        return heldValues;
    }

    if (path === '/configuration/meterValues')
        return heldValues;

    if (path === '/status/meters' && heldStates !== null)
        return heldStates;

    if (path === '/status/meters')
        return { meters: [ { evse: 1, label: 'A', endpoint: { host: '10.0.0.5', port: 802, unit: 1 }, state: 'noIdentity',
                             since: '2026-10-19T10:00:00.000Z', error: 'There is no TLS identity in this station\'s certificate store whose certificate carries a SunSpec role.' },
                           { evse: 2, label: 'B', endpoint: { host: '10.0.0.6', port: 802, unit: 1 }, state: 'reading', since: '2026-10-19T10:00:00.000Z', error: null,
                             connection: { protocol: 'Tls13', cipherSuite: 'TLS_AES_128_GCM_SHA256', meter: null, judged: 'accepted',
                                           identity: { id: 'aaaaaaaaaaaaaaaa', label: 'Meter reader', role: 'ReadOnlySunSpec', subject: 'CN=Reader' },
                                           sunSpec: { base: 40000, models: [ { id: 1, address: 40002, length: 66 }, { id: 101, address: 40070, length: 50 }, { id: 203, address: 40122, length: 105 } ], meter: 203 } },
                             reading: null } ] };

    if (path === '/meters/sessions')
        return { timestamp: '2026-10-20T10:00:00.000Z', sessions: [
                     { id: 'b2', evse: 1, startedAt: '2026-10-20T09:00:00.000Z', state: 'unsigned', stoppedAt: '2026-10-20T09:30:00.000Z',
                       error: 'There is no TLS identity to write to the meter at 10.0.0.5:802 with.' },
                     { id: 'a1', evse: 1, startedAt: '2026-10-20T08:00:00.000Z', state: 'signed', stoppedAt: '2026-10-20T08:30:00.000Z',
                       identificationType: 'ISO14443', identification: '04A2112233', startValue: 100, stopValue: 112.5, energy_kWh: 12.5,
                       verification: 'ValidSignature', ocmf: 'OCMF|{}|{}', publicKey: '3059' },
                     { id: 'c3', evse: 2, startedAt: '2026-10-20T07:00:00.000Z', state: 'signed', verification: 'InvalidSignature', ocmf: 'OCMF|{}|{}' }
                 ] };

    if (path === '/meters/modbus' && method === 'POST' && ('credentials' in (body as object) || 'newConnection' in (body as object))) {
        const query = body as ModbusQueryAsk;
        // ChargingStation.MeterQueries.cs: during a transaction, no write but as a role that may.
        if (query.function === 6 && query.credentials === 'Ephemeral')
            return refused(403, 'A transaction runs at A, and then a write goes to its meter only as someone this station knows may write.',
                           { status: 'Rejected', reasonCode: 'WriteRoleRequired', evse: 1,
                             error: 'A transaction runs at A, and then a write goes to its meter only as someone this station knows may write.' });
        return { status: 'Accepted', evse: 1, unit: 1, function: 3, address: query.address, count: query.count, transport: 'mbaps', url: 'mbaps://10.0.0.5:802',
                 connection: 'New', outcome: query.credentials === 'None' ? 'Refused' : 'Answered',
                 registers: query.credentials === 'None' ? undefined : [ 0x5375, 0x6E53 ],
                 requestPDU: '039C400002', responsePDU: query.credentials === 'None' ? undefined : '030453756E53',
                 signedInAs: query.credentials === 'None' ? { credentials: 'None', method: 'None' }
                                                          : { credentials: 'Named', method: 'Certificate', identity: query.identity, role: 'GridServiceSunSpec' },
                 meter: { accepted: true, status: 'Accepted', tlsVersion: 'TLSv1.3', cipherSuite: 'TLS_AES_128_GCM_SHA256' },
                 runtime: 14,
                 error: query.credentials === 'None' ? 'The meter refused the handshake.' : undefined };
    }

    if (path === '/meters/modbus' && method === 'POST') {
        const ask = body as ModbusAsk;
        return ask.function === 3
                   ? { at: '2026-10-19T10:00:00.000Z', endpoint: { host: '10.0.0.5', port: 802, unit: 1 }, function: 3, name: 'Read Holding Registers',
                       operation: 'read', address: ask.address, count: ask.count, request: '039C400002', response: '030453756E53', outcome: 'answered',
                       identity: { id: 'aaaaaaaaaaaaaaaa', label: 'Meter reader', role: 'ReadOnlySunSpec', subject: 'CN=Reader' },
                       registers: [ { address: 40000, value: 0x5375 }, { address: 40001, value: 0x6E53 } ], ms: 12.5 }
                   : { at: '2026-10-19T10:00:00.000Z', endpoint: { host: '10.0.0.5', port: 802, unit: 1 }, function: ask.function, name: 'Write Multiple Registers',
                       operation: 'write', address: ask.address, count: ask.values?.length ?? 1, request: '109C9E0002040001CAFE', response: '109C9E0002',
                       outcome: 'exception', exception: { code: 1, name: 'IllegalFunction' },
                       identity: { id: 'bbbbbbbbbbbbbbbb', label: 'Meter writer', role: 'GridServiceSunSpec', subject: 'CN=Writer' } };
    }

    return undefined;

}

const everything = [ 'meters:read', 'meters:edit', 'meters:run' ];

async function opened(Permissions = everything, Station = aStation(), States: MeterStates | null = null): Promise<HTMLElement> {
    held       = Station;
    heldValues = someValues();
    heldStates = States;
    return open(metersPage, '/configuration/meters', Permissions, station, root => root.querySelector('#panel-evse-1') !== null);
}

const form    = (EVSE: number) => `#meter-form-${EVSE}`;
const client  = (EVSE: number) => `#modbus-form-${EVSE}`;
const panel   = (root: HTMLElement, EVSE: number) => root.querySelector<HTMLElement>(`#panel-evse-${EVSE}`)!;
const saved   = (root: HTMLElement, EVSE = 1) => root.querySelector(`${form(EVSE)} .form-notice`)?.textContent === 'Saved.';
const sent    = <T>(Path: string) => asked.filter(one => one.path === Path && one.method !== 'GET').map(one => one.body as T);
const values  = '#meter-values-form';
const boxes   = (root: HTMLElement) => [...root.querySelectorAll<HTMLInputElement>(`${values} input[name="measurand"]`)];


describe('the Meters page', () => {

    it('says what the owner of a transaction is told while it runs, and saves how often and what', async () => {

        const root = await opened();

        await until(() => root.querySelector(values) !== null, 'what is told while a transaction runs is not shown');

        assert.equal(field(root, values, 'interval').value, '0');
        assert.deepEqual(boxes(root).filter(box => box.checked).map(box => box.value), [ 'Energy.Active.Import.Register' ]);
        assert.equal(boxes(root).length, 6, 'not every measurand the station measures is offered');

        type(field(root, values, 'interval'), ' 60 ');
        boxes(root).find(box => box.value === 'Power.Active.Import')!.click();

        submit(root, values);
        await until(() => root.querySelector(`${values} .form-notice`)?.textContent === 'Saved.', 'not saved');

        assert.deepEqual(sent<MeterValuesUpdate>('/configuration/meterValues'),
                         [ { interval: 60, measurands: [ 'Energy.Active.Import.Register', 'Power.Active.Import' ], publicKey: 'OncePerTransaction' } ]);
        assert.equal(field(root, values, 'interval').value, '60', 'the page does not show what was saved');
        assert.equal(sent<MeterUpdate>('/configuration/meters').length, 0, 'a meter was saved along');

    });

    it('says whether the meter\'s key goes with what it signed, and saves Never', async () => {

        const root = await opened();
        await until(() => root.querySelector(values) !== null, 'what is told while a transaction runs is not shown');

        const key = field<HTMLSelectElement>(root, values, 'publicKey');

        assert.equal(key.value, 'OncePerTransaction');
        assert.deepEqual([...key.options].map(option => option.value), [ 'OncePerTransaction', 'EveryMeterValue', 'Never' ]);

        change(key, 'Never');
        submit(root, values);
        await until(() => root.querySelector(`${values} .form-notice`)?.textContent === 'Saved.', 'not saved');

        assert.equal(sent<MeterValuesUpdate>('/configuration/meterValues')[0]?.publicKey, 'Never');
        assert.equal(field<HTMLSelectElement>(root, values, 'publicKey').value, 'Never', 'the page does not show what was saved');

    });

    it('sends no interval that is none, and keeps one the station refused typed with why', async () => {

        const root = await opened();
        await until(() => root.querySelector(values) !== null, 'what is told while a transaction runs is not shown');

        const error = () => root.querySelector(`${values} .form-error`)?.textContent ?? '';

        type(field(root, values, 'interval'), '1.5');
        submit(root, values);

        await until(() => error() !== '', 'an interval that is none was not refused');
        assert.match(error(), /whole number/);
        assert.equal(sent('/configuration/meterValues').length, 0, 'an interval that is none was sent');

        type(field(root, values, 'interval'), '90000');
        submit(root, values);

        await until(() => /more than 86400/.test(error()), 'the refusal was not said');
        assert.equal(field(root, values, 'interval').value, '90000', 'what was typed went');

    });

    it('offers nothing to change of it to somebody who may only read the meters', async () => {

        const root = await opened([ 'meters:read' ]);
        await until(() => root.querySelector(values) !== null, 'what is told while a transaction runs is not shown');

        assert.equal(field(root, values, 'interval').disabled, true);
        assert.equal(field<HTMLSelectElement>(root, values, 'publicKey').disabled, true, 'the meter\'s key can be chosen');
        assert.ok(boxes(root).every(box => box.disabled), 'a measurand can be ticked');
        assert.equal(root.querySelector(`${values} button[type="submit"]`), null, 'it offers a save');

    });

    it('lists the sessions the meter of an EVSE signed, with what ChargyCore said, and why one is not signed', async () => {

        const root = await opened();

        const rows = [...panel(root, 1).querySelectorAll<HTMLElement>('.signed-sessions tbody tr')];

        assert.deepEqual(rows.map(row => row.dataset.session), [ 'b2', 'a1' ], 'not the sessions of this EVSE, the newest first');
        assert.match(rows[0]!.querySelector('.signed-state')!.textContent!, /not signed/);
        assert.match(rows[0]!.querySelector('.signed-error')!.textContent!, /no TLS identity to write/);
        assert.match(rows[1]!.textContent!.replace(/\s+/g, ' '), /12\.5 kWh ISO14443 04A2112233 signed, verified/);
        assert.equal(rows[0]!.querySelector('.signed-download'), null, 'a session without a document offers one');
        assert.notEqual(rows[1]!.querySelector('.signed-download'), null, 'its document is not offered');

        assert.match(panel(root, 2).querySelector('.signed-sessions')!.textContent!, /signed, InvalidSignature/);

    });

    it('saves the tariff and the EVSE id the sessions of a meter are signed with', async () => {

        const root = await opened();

        type(field(root, form(1), 'tariffText'), '  001;EUR;0;35;0;0 ');
        type(field(root, form(1), 'evseId'),     'DE*GEF*E0001*1');

        submit(root, form(1));

        await until(() => saved(root), 'not saved');

        const update = sent<MeterUpdate>('/configuration/meters').at(-1)!;

        assert.equal(update.tariffText, '001;EUR;0;35;0;0');
        assert.equal(update.evseId,     'DE*GEF*E0001*1');
        assert.equal(field<HTMLInputElement>(root, form(1), 'tariffText').value, '001;EUR;0;35;0;0', 'the page does not show what was saved');

    });

    it('has a tab for each EVSE\'s meter, opens on the first, and offers the identities of a SunSpec role to read and to write', async () => {

        const root = await opened();

        assert.deepEqual([...root.querySelectorAll('[role="tab"]')].map(tab => tab.textContent!.trim()), [ 'EVSE A', 'EVSE B' ]);
        assert.equal(panel(root, 1).hidden, false);
        assert.equal(panel(root, 2).hidden, true);

        const writers = [...field<HTMLSelectElement>(root, form(1), 'writeIdentity').options].map(option => option.textContent!.trim());

        assert.deepEqual(writers, [ 'nobody - nothing is written to it', 'Meter reader (ReadOnlySunSpec)', 'Meter writer (GridServiceSunSpec)' ]);
        assert.match(panel(root, 1).querySelector('.meter-error')!.textContent!, /SunSpec role/, 'how the meter goes now is not said');

    });

    it('says which SunSpec models a meter has, and which one it is read by', async () => {

        const station = aStation();
        station.meters[1] = aMeter(2, 'B', '10.0.0.6');

        const root = await opened(everything, station);

        assert.equal(panel(root, 2).querySelector('.meter-sunspec')!.textContent!.replace(/\s+/g, ' ').trim(), 'from 40000, models 1, 101, 203 - read by 203');

    });

    it('saves how the meter of the EVSE whose tab it is is read, and leaves the others as they were', async () => {

        const root = await opened();

        root.querySelector<HTMLButtonElement>('#tab-evse-2')!.click();

        type(field(root, form(2), 'host'), ' meter-b.local ');
        change(field<HTMLSelectElement>(root, form(2), 'readIdentity'),  'aaaaaaaaaaaaaaaa');
        change(field<HTMLSelectElement>(root, form(2), 'writeIdentity'), 'bbbbbbbbbbbbbbbb');
        type(field<HTMLTextAreaElement>(root, form(2), 'pinCertificates'), 'AB'.repeat(32));

        submit(root, form(2));
        await until(() => saved(root, 2) && meterOf(2).read, 'the second EVSE\'s meter was not saved');

        const update = sent<MeterUpdate>('/configuration/meters')[0];

        assert.equal(update.evse,                    2);
        assert.equal(update.host,                    'meter-b.local');
        assert.equal(update.port,                    null, 'a port not typed was sent as something');
        assert.deepEqual(update.identities,          { read: 'aaaaaaaaaaaaaaaa', write: 'bbbbbbbbbbbbbbbb' });
        assert.equal(update.certificateFingerprint,  'ab'.repeat(32));
        assert.deepEqual(update.pinsAsShown,         {}, 'what the page showed it held to was not said');
        assert.equal(meterOf(1).host,                '10.0.0.5', 'the first EVSE\'s meter was changed by a save of the second');

        assert.equal(field(root, form(2), 'port').value, '802', 'the port the station took is not shown');

    });

    it('saves what a meter is read for and how long its reading counts, and refuses a time that is none before asking', async () => {

        const root = await opened();

        assert.equal(field<HTMLSelectElement>(root, form(1), 'purpose').value, 'other');
        assert.equal(field(root, form(1), 'readingTimeout').placeholder, '8', 'the station\'s own time is not shown');

        type(field(root, form(1), 'readingTimeout'), '0');
        submit(root, form(1));

        await until(() => (root.querySelector(`${form(1)} .form-error`)?.textContent ?? '') !== '', 'a time of none was not refused');

        assert.match(root.querySelector(`${form(1)} .form-error`)!.textContent!, /from 1 to 3600/);
        assert.equal(sent<MeterUpdate>('/configuration/meters').length, 0, 'a time of none was sent');

        change(field<HTMLSelectElement>(root, form(1), 'purpose'), 'gridConnection');
        type(field(root, form(1), 'readingTimeout'), '30');
        submit(root, form(1));

        await until(() => saved(root), 'what the meter is read for was not saved');

        const update = sent<MeterUpdate>('/configuration/meters')[0];

        assert.equal(update.purpose,         'gridConnection');
        assert.equal(update.readingTimeout,  30);
        assert.equal(field<HTMLSelectElement>(root, form(1), 'purpose').value, 'gridConnection', 'what the station took is not shown');
        assert.equal(field(root, form(1), 'readingTimeout').value,             '30');

        type(field(root, form(1), 'readingTimeout'), '');
        submit(root, form(1));

        await until(() => sent<MeterUpdate>('/configuration/meters').length === 2 && meterOf(1).readingTimeout === null, 'the station\'s own time was not asked for');

        assert.equal(sent<MeterUpdate>('/configuration/meters')[1].readingTimeout, null);
        assert.equal(meterOf(1).purpose, 'gridConnection', 'what it is read for went with the time');

    });

    it('shows the power and the energy a meter read, imported and exported, and none once that reading no longer counts', async () => {

        const reading = { at: '2026-12-11T10:00:05.000Z', manufacturer: 'GraphDefined', model: 'M1', version: '1', serialNumber: '42',
                          power_W:      { all: -1500, L1: -500, L2: -500, L3: -500 },
                          current_A:    { all: null, L1: null, L2: null, L3: null },
                          voltage_V:    { all: null, L1: null, L2: null, L3: null },
                          frequency_Hz: 50, imported_Wh: 12345, exported_Wh: 2500 };

        const standing = (State: string): MeterStates => ({ meters: [
                             { evse: 1, label: 'A', endpoint: { host: '10.0.0.5', port: 802, unit: 1 }, state: State,
                               since: '2026-12-11T10:00:00.000Z', error: null, reading } ] });

        let root = await opened(everything, aStation(), standing('reading'));

        const text = (Selector: string) => panel(root, 1).querySelector(Selector)?.textContent?.replace(/\s+/g, ' ').trim();

        assert.equal(text('.meter-power'),  '0 W imported, 1500 W exported');
        assert.equal(text('.meter-energy'), '12.345 kWh imported, 2.500 kWh exported');
        assert.match(text('.meter-state')!, /^reading, since /);

        root = await opened(everything, aStation(), standing('unreachable'));

        assert.equal(panel(root, 1).querySelector('.meter-power'),  null, 'a reading that no longer counts is shown');
        assert.equal(panel(root, 1).querySelector('.meter-energy'), null, 'a reading that no longer counts is shown');
        assert.match(text('.meter-stale')!, /no longer counts/);
        assert.equal(text('.meter-state'), 'unreachable', 'it is said to be unreachable since it began to be read');

    });

    it('reads a meter nowhere once its host is cleared, and keeps a refusal typed with why', async () => {

        const root = await opened();

        type(field(root, form(1), 'host'), 'nowhere.invalid');
        submit(root, form(1));

        await until(() => (root.querySelector(`${form(1)} .form-error`)?.textContent ?? '') !== '', 'the refusal was not said');

        assert.match(root.querySelector(`${form(1)} .form-error`)!.textContent!, /no host a meter can be reached at/);
        assert.equal(field(root, form(1), 'host').value, 'nowhere.invalid', 'what was typed went');

        type(field(root, form(1), 'host'), '');
        submit(root, form(1));

        await until(() => saved(root) && !meterOf(1).read, 'the meter is still read');

    });

    it('reads registers as the identity to read with, and shows them down to the hexadecimal and the text', async () => {

        const root = await opened();

        field(root, client(1), 'address').value = '40000';
        field(root, client(1), 'count').value   = '2';

        assert.match(root.querySelector(`${client(1)} .modbus-as`)!.textContent!, /least role that may read/);

        submit(root, client(1));
        await until(() => panel(root, 1).querySelector('table.modbus-registers') !== null, 'what came back was not drawn');

        assert.deepEqual(sent<ModbusAsk>('/meters/modbus'), [ { evse: 1, function: 3, address: 40000, count: 2 } ]);

        const rows = [...panel(root, 1).querySelectorAll('.table-scroll table.modbus-registers tbody tr')].map(row => row.textContent!.replace(/\s+/g, ' ').trim());

        assert.deepEqual(rows, [ '40000 21365 0x5375 21365 Su', '40001 28243 0x6E53 28243 nS' ]);
        assert.match(panel(root, 1).textContent!, /03 9C 40 00 02/, 'what was sent is not shown');
        assert.match(panel(root, 1).textContent!, /Meter reader \(ReadOnlySunSpec\)/);

    });

    it('writes several registers as the identity to write with, and says what the meter refused', async () => {

        const writes = aStation();
        writes.meters[0].identities = { read: null, write: 'bbbbbbbbbbbbbbbb' };

        const root = await opened(everything, writes);

        change(field<HTMLSelectElement>(root, client(1), 'function'), '16');

        await until(() => root.querySelector(`${client(1)} [name="values"]`) !== null, 'the values to write are not asked for');

        assert.match(root.querySelector(`${client(1)} .modbus-as`)!.textContent!, /Written as Meter writer \(GridServiceSunSpec\)/);

        field(root, client(1), 'address').value = '40094';
        type(field(root, client(1), 'values'), '1, 0xCAFE');

        submit(root, client(1));
        await until(() => panel(root, 1).querySelector('.modbus-answer') !== null, 'what came back was not drawn');

        assert.deepEqual(sent<ModbusAsk>('/meters/modbus'), [ { evse: 1, function: 16, address: 40094, values: [ 1, 0xCAFE ] } ]);
        assert.match(panel(root, 1).querySelector('.modbus-answer')!.textContent!, /refused: IllegalFunction \(1\)/);

    });

    it('writes nothing for somebody who may only read the meters, and refuses values that are none before asking', async () => {

        const reader = await opened([ 'meters:read', 'meters:edit' ]);

        change(field<HTMLSelectElement>(reader, client(1), 'function'), '6');
        await until(() => reader.querySelector(`${client(1)} [name="values"]`) !== null, 'the value to write is not asked for');

        assert.equal(reader.querySelector<HTMLButtonElement>(`${client(1)} button[type="submit"]`)!.disabled, true,
                     'somebody who may not write to a meter is offered a write');

        const writer = await opened();

        change(field<HTMLSelectElement>(writer, client(1), 'function'), '6');
        await until(() => writer.querySelector(`${client(1)} [name="values"]`) !== null, 'the value to write is not asked for');

        type(field(writer, client(1), 'values'), '0x1FFFF');
        submit(writer, client(1));

        await until(() => (writer.querySelector(`${client(1)} .form-error`)?.textContent ?? '') !== '', 'the value that is none was not refused');

        assert.equal(sent<ModbusAsk>('/meters/modbus').length, 0, 'a value that is none was sent');

    });

    it('asks as another identity of the store, or with nothing, as a QueryModbus, and shows whom it showed the meter', async () => {

        const root = await opened();

        change(field<HTMLSelectElement>(root, client(1), 'signIn'), 'identity:bbbbbbbbbbbbbbbb');
        await until(() => /as Meter writer \(GridServiceSunSpec\), whatever its role/.test(root.querySelector(`${client(1)} .modbus-as`)!.textContent!),
                    'what it is asked as is not said');

        field(root, client(1), 'address').value = '40000';
        field(root, client(1), 'count').value   = '2';

        submit(root, client(1));
        await until(() => panel(root, 1).querySelector('table.modbus-registers') !== null, 'what came back was not drawn');

        assert.deepEqual(sent<ModbusQueryAsk>('/meters/modbus'), [ { evse: 1, function: 3, address: 40000, count: 2, credentials: 'Configured', identity: 'bbbbbbbbbbbbbbbb' } ]);

        const answer = panel(root, 1).querySelector('.modbus-answer')!.textContent!.replace(/\s+/g, ' ');

        assert.match(answer, /Answered/);
        assert.match(answer, /As named, Meter writer, a certificate \(GridServiceSunSpec\)/);
        assert.match(answer, /TLSv1\.3/);
        assert.match(answer, /40001 28243 0x6E53/);

        change(field<HTMLSelectElement>(root, client(1), 'signIn'), 'none');
        field(root, client(1), 'newConnection').checked = true;

        submit(root, client(1));
        await until(() => /Refused/.test(panel(root, 1).querySelector('.modbus-answer')!.textContent!), 'the refusal was not drawn');

        assert.deepEqual(sent<ModbusQueryAsk>('/meters/modbus')[1], { evse: 1, function: 3, address: 40000, count: 2, credentials: 'None', newConnection: true });
        assert.match(panel(root, 1).textContent!, /The meter refused the handshake/);

    });

    it('says why a QueryModbus sent nothing, with its reason code', async () => {

        const root = await opened();

        change(field<HTMLSelectElement>(root, client(1), 'function'), '6');
        await until(() => root.querySelector(`${client(1)} [name="values"]`) !== null, 'the value to write is not asked for');

        change(field<HTMLSelectElement>(root, client(1), 'signIn'), 'ephemeral');
        type(field(root, client(1), 'values'), '1');

        submit(root, client(1));
        await until(() => panel(root, 1).querySelector('.modbus-answer') !== null, 'why nothing was sent was not drawn');

        const answer = panel(root, 1).querySelector('.modbus-answer')!.textContent!;

        assert.match(answer, /Nothing sent/);
        assert.match(answer, /WriteRoleRequired/);
        assert.match(answer, /only as someone this station knows may write/);
        assert.equal(root.querySelector(`${client(1)} .form-error`)!.textContent, '', 'a rejection was said as an error of the page');

    });

    it('is held by what is typed and not saved or asked, and not by a request that was asked', async () => {

        const root = await opened();

        type(field(root, client(1), 'address'), '40070');
        assert.equal(unsaved.any(), true, 'a request typed and not asked does not hold the page');

        submit(root, client(1));
        await until(() => panel(root, 1).querySelector('table.modbus-registers') !== null, 'what came back was not drawn');

        assert.equal(unsaved.any(), false, 'a request that was asked holds the page');
        assert.equal(field(root, client(1), 'address').value, '40070', 'the request asked went from its fields');

        type(field(root, form(1), 'host'), '10.0.0.6');
        assert.equal(unsaved.any(), true, 'a change to how the meter is read does not hold the page');

    });

});


describe('the register values typed into a write', () => {

    it('are decimal or hexadecimal, separated by commas or blanks', () => {
        assert.deepEqual(registerValues('1, 0xCAFE 65535;0x0'), [ 1, 0xCAFE, 65535, 0 ]);
    });

    it('are refused where one is none, or there are none', () => {
        assert.match(registerValues('1, 65536')   as string, /'65536' is no register value/);
        assert.match(registerValues('-1')         as string, /'-1' is no register value/);
        assert.match(registerValues('  ')         as string, /Say what is written/);
    });

});
