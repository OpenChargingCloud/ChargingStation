/**
 * The Tickets page drawn, in a document of happy-dom, against a stand-in
 * station: who the station is to a ticket and whether that is enough, the
 * ticket issuers and the status list of each EMSP, the clock floor; the
 * limits saved all at once, an emptied EMSP taking its row away and an
 * emptied field limiting nothing; a refusal kept with what is typed; and
 * somebody who may only read them told so.
 *
 * Run with `npm test`.
 */

import { field, open, refused, submit, until, type Asked } from '../../test/station.ts';

import { strict as assert }  from 'node:assert';
import { describe, it }      from 'node:test';

import type { StationKeyState, TicketLimits, Tickets, TicketsConfiguration } from '../api/client.ts';

const { ticketsPage } = await import('./tickets.ts');


let held: Tickets;

/** What the last save sent. */
let sent: Record<string, TicketLimits> | undefined;

/** Refuses every change where told to. */
let refuseChanges = false;

function aStation(): Tickets {
    return {
        now:         '2027-01-01T12:00:00Z',
        clockFloor:  '2027-01-01T00:00:00Z',
        startedOn:   2,
        identity:    {
            partyId:   'DE*GEF',
            country:   'DE',
            evses:     [ { id: 1, evseId: 'DE*GEF*E2*1', powerTypes: [ 'AC_3_PHASE' ] },
                         { id: 2, evseId: null,          powerTypes: [ 'DC' ] } ],
            complete:  true,
            why:       null
        },
        limits:      { '*': { kW: 22, minutes: 120, kWh: 40 }, 'DE*GDF': { kWh: 20 } },
        emsps:       [ {
            emsp:        'DE*GDF',
            issuers:     [ { algorithm: 'ES256', kid: 'AB'.repeat(32), notAfter: '2028-01-01T00:00:00Z', valid: true } ],
            statusList:  { iat: '2027-01-01T00:00:00Z', exp: '2027-01-02T00:00:00Z', revoked: 3, over: false }
        } ],
        stationKey:  anUncertifiedKey(),
        file:        'tickets.json'
    };
}

function anUncertifiedKey(): StationKeyState {
    return {
        keyId:        '0a1b2c3d4e5f6071',
        fingerprint:  'CD'.repeat(32),
        publicKey:    '-----BEGIN PUBLIC KEY-----\nMFkw\n-----END PUBLIC KEY-----',
        algorithm:    'ES256',
        subject:      'CN=DE*GEF*S2',
        certified:    false,
        certificate:  null,
        issuer:       null,
        notAfter:     null,
        askedAt:      null,
        askedOver:    null,
        warning:      "The station key is not certified: an app cannot follow its challenge to the CPO's root."
    };
}

/** What was posted to the station key, in order. */
let posted: string[] = [];

function configuration(): TicketsConfiguration {
    return { limits: held.limits, maxKW: 4000, maxMinutes: 10080, maxKWh: 10000, file: 'chargingstation.json' };
}

function station({ method, path, body }: Asked): unknown {

    if (path === '/configuration/tickets' && method === 'PUT') {
        if (refuseChanges)
            return refused(400, "'limits.DE*GDF.kWh' must be more than 0 and at most 10000.");
        sent = (body as { limits: Record<string, TicketLimits> }).limits;
        held = { ...held, limits: sent };
        return configuration();
    }

    if (path === '/configuration/tickets')
        return configuration();

    if (path === '/tickets/stationKey/certificate' && method === 'POST') {
        posted.push(path);
        if (refuseChanges)
            return refused(409, 'This station is not connected to a CSMS right now, so there is nobody to ask for the certificate of its station key.');
        return { ...held.stationKey, askedAt: '2027-01-01T12:00:00Z', askedOver: 'OCPP 2.1',
                 said: 'The CSMS accepted the request for the station key 0a1b2c3d4e5f6071. Its certificate comes in CertificateSigned.' };
    }

    if (path === '/tickets/stationKey' && method === 'POST') {
        posted.push(path);
        return { ...held.stationKey, keyId: '9f8e7d6c5b4a3921', fingerprint: 'EF'.repeat(32),
                 said: 'The new station key 9f8e7d6c5b4a3921 signs from now on, without a certificate until a CSMS is asked for one.' };
    }

    if (path === '/tickets')
        return held;

    return undefined;

}

async function opened(Station: Partial<Tickets> = {},
                      Permissions = [ 'tickets:read', 'tickets:edit' ]): Promise<HTMLElement> {
    held          = { ...aStation(), ...Station };
    sent          = undefined;
    posted        = [];
    refuseChanges = false;
    return open(ticketsPage, '/configuration/tickets', Permissions,
                station, root => root.querySelector('#ticket-limits-form') !== null);
}

const limit = (root: HTMLElement, name: string) => field(root, '#ticket-limits-form', name);
const text  = (root: HTMLElement) => root.textContent!.replace(/\s+/g, ' ');


describe('the Tickets page', () => {

    it('says who the station is to a ticket, what it holds of each EMSP, and its clock floor', async () => {

        const root = await opened();

        assert.match(text(root), /Starts a charge on a ticket by itself\./);
        assert.match(text(root), /Party ID\s*DE\*GEF/);

        const evses = [...root.querySelectorAll('#ticket-evses tbody tr')].map(row => row.textContent!.replace(/\s+/g, ' ').trim());
        assert.deepEqual(evses, [ '1 DE*GEF*E2*1 AC_3_PHASE', '2 - DC' ]);

        const emsp = root.querySelector<HTMLElement>('.ticket-emsp[data-emsp="DE*GDF"]');
        assert.ok(emsp, 'the EMSP is not shown');
        assert.match(emsp.textContent!, /ES256/);
        assert.match(emsp.textContent!.replace(/\s+/g, ' '), /3 ticket\(s\) taken back/);
        assert.match(text(root), /2 ticket\(s\) not over yet/);

    });

    it('says why the station starts no ticket by itself, where it does not', async () => {

        const root = await opened({ identity: { ...aStation().identity, partyId: null, complete: false,
                                                why: "The operator has no party id: 'operator.partyId', such as \"DE*GEF\"." } });

        assert.match(text(root), /Starts no charge on a ticket by itself: The operator has no party id/);

    });

    it('saves the limits all at once - an emptied EMSP takes its row away, an emptied field limits nothing', async () => {

        const root = await opened();

        // "*" first, then DE*GDF, then the row for another.
        assert.equal(limit(root, 'emsp-0').value, '*');
        assert.equal(limit(root, 'emsp-1').value, 'DE*GDF');
        assert.equal(limit(root, 'emsp-2').value, '');

        limit(root, 'kW-0').value       = '';
        limit(root, 'emsp-1').value     = '';
        limit(root, 'emsp-2').value     = 'de*xyz';
        limit(root, 'minutes-2').value  = '60';

        submit(root, '#ticket-limits-form');
        await until(() => /^Saved/.test(root.querySelector('#ticket-limits-form .form-notice')?.textContent ?? ''), 'the limits were not saved');

        assert.deepEqual(sent, { '*': { minutes: 120, kWh: 40 }, 'DE*XYZ': { minutes: 60 } });

        // Drawn again as the station took them, and a row for another below.
        assert.equal(limit(root, 'emsp-1').value, 'DE*XYZ');
        assert.equal(limit(root, 'emsp-2').value, '');

    });

    it('keeps what is typed into limits the station refused, and says why', async () => {

        const root = await opened();

        refuseChanges = true;
        limit(root, 'kWh-1').value = '0';

        submit(root, '#ticket-limits-form');
        await until(() => (root.querySelector('#ticket-limits-form .form-error')?.textContent ?? '') !== '', 'the refusal was not said');

        assert.match(root.querySelector('#ticket-limits-form .form-error')!.textContent!, /more than 0/);
        assert.equal(limit(root, 'kWh-1').value, '0', 'what was typed went');

    });

    it('links who the station is to the Operator page, for whoever may change it there', async () => {

        const mayNot = await opened();

        assert.equal(mayNot.querySelector('#ticket-operator-link'), null, 'linked for somebody who may not change the operator');
        assert.match(text(mayNot), /operator\.partyId/);

        const may = await opened({}, [ 'tickets:read', 'tickets:edit', 'operator:read', 'operator:edit' ]);

        assert.match(may.querySelector<HTMLAnchorElement>('#ticket-operator-link')?.getAttribute('href') ?? '', /\/configuration\/operator$/);

    });

    it('tells somebody who may only read them so, and lets them change nothing', async () => {

        const root = await opened({}, [ 'tickets:read' ]);

        assert.match(root.querySelector('.notice')!.textContent!, /may look at the charging tickets but not change what is taken of them/);
        assert.equal(limit(root, 'kW-0').disabled, true);
        assert.equal(root.querySelector('#ticket-limits-form button[type="submit"]'), null);
        assert.equal(root.querySelector('#station-key-actions'), null, 'the station key may be changed by somebody who may only read the tickets');

    });

    it('shows the station key, and warns that it is not certified', async () => {

        const root = await opened();

        assert.equal(root.querySelector('#station-key-fingerprint')?.textContent, 'CD'.repeat(32));
        assert.match(root.querySelector('#station-key-certified')!.textContent!, /^\s*no\s*$/);
        assert.match(root.querySelector('#station-key-warning')!.textContent!, /not certified/);

        const certified = await opened({ stationKey: { ...anUncertifiedKey(), certified: true, certificate: 'abc', issuer: 'CN=CPO Tickets CA',
                                                       notAfter: '2028-01-01T00:00:00Z', warning: null } });

        assert.equal(certified.querySelector('#station-key-warning'), null);
        assert.match(certified.querySelector('#station-key-certified')!.textContent!, /by CN=CPO Tickets CA until/);

    });

    it('asks for the certificate of the station key, and makes a new one, saying what the station said', async () => {

        const root = await opened();

        root.querySelector<HTMLButtonElement>('#station-key-certify')!.click();
        await until(() => /CSMS accepted/.test(root.querySelector('#station-key .form-notice')?.textContent ?? ''), 'what the station said was not shown');

        assert.match(text(root), /Certificate asked for\s*\S.* over OCPP 2\.1/);

        root.querySelector<HTMLButtonElement>('#station-key-new')!.click();
        await until(() => /new station key 9f8e7d6c5b4a3921/.test(root.querySelector('#station-key .form-notice')?.textContent ?? ''), 'the new key was not said');

        assert.equal(root.querySelector('#station-key-fingerprint')?.textContent, 'EF'.repeat(32));
        assert.deepEqual(posted, [ '/tickets/stationKey/certificate', '/tickets/stationKey' ]);

    });

    it('says why the certificate of the station key could not be asked for', async () => {

        const root = await opened();

        refuseChanges = true;

        root.querySelector<HTMLButtonElement>('#station-key-certify')!.click();
        await until(() => (root.querySelector('#station-key .form-error')?.textContent ?? '') !== '', 'the refusal was not said');

        assert.match(root.querySelector('#station-key .form-error')!.textContent!, /not connected to a CSMS/);

    });

});
