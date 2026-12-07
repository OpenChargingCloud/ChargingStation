/**
 * The Operator page drawn, in a document of happy-dom, against a stand-in
 * station: who runs it - its name, language, party id and country -, its logo
 * and its providers only shown; the four saved, an emptied one taken away
 * and a party id sent in capitals; a refusal kept with what is typed; and
 * somebody who may only read it told so.
 *
 * Run with `npm test`.
 */

import { field, open, refused, submit, until, type Asked } from '../../test/station.ts';

import { strict as assert }  from 'node:assert';
import { describe, it }      from 'node:test';

import type { OperatorConfiguration, OperatorUpdate } from '../api/client.ts';

const { operatorPage } = await import('./operator.ts');


let held: OperatorConfiguration;

/** What the last save sent. */
let sent: OperatorUpdate | undefined;

/** Refuses every change where told to. */
let refuseChanges = false;

function aStation(): OperatorConfiguration {
    return {
        name:          'GraphDefined',
        language:      'de',
        partyId:       null,
        country:       'DE',
        stationId:     'DE*GEF*S2',
        logo:         { file: 'operator.svg', url: null, embedded: false },
        emps:          [ { id: 'ionity', name: 'IONITY', tokenPrefixes: [ '04A2' ],
                           logo: { file: null, url: null, embedded: true } } ],
        offlineCards:  'deny',
        tickets:       { complete: false, why: "The operator has no party id: 'operator.partyId', such as \"DE*GEF\"." },
        limits:        { name: 60, language: 12, stationId: 48 },
        file:          'chargingstation.json'
    };
}

function station({ method, path, body }: Asked): unknown {

    if (path === '/configuration/operator' && method === 'PUT') {
        if (refuseChanges)
            return refused(400, '\'operator.partyId\' is a party id such as "DE*GEF".');
        sent = body as OperatorUpdate;
        held = { ...held, ...sent,
                 tickets: sent.partyId ? { complete: true, why: null } : held.tickets } as OperatorConfiguration;
        return held;
    }

    if (path === '/configuration/operator')
        return held;

    return undefined;

}

async function opened(Station: Partial<OperatorConfiguration> = {},
                      Permissions = [ 'operator:read', 'operator:edit' ]): Promise<HTMLElement> {
    held          = { ...aStation(), ...Station };
    sent          = undefined;
    refuseChanges = false;
    return open(operatorPage, '/configuration/operator', Permissions,
                station, root => root.querySelector('#operator-form') !== null);
}

const input = (root: HTMLElement, name: string) => field(root, '#operator-form', name);
const text  = (root: HTMLElement) => root.textContent!.replace(/\s+/g, ' ');


describe('the Operator page', () => {

    it('shows who runs the station, and its logo and providers as what is not changed here', async () => {

        const root = await opened();

        assert.equal(input(root, 'name').value,      'GraphDefined');
        assert.equal(input(root, 'language').value,  'de');
        assert.equal(input(root, 'partyId').value,   '');
        assert.equal(input(root, 'country').value,   'DE');
        assert.equal(input(root, 'stationId').value, 'DE*GEF*S2');

        assert.match(text(root), /Starts no charge on a ticket by itself: The operator has no party id/);
        assert.match(root.querySelector('#operator-logo')!.textContent!, /the file operator\.svg, put up over SFTP/);

        const providers = [...root.querySelectorAll('#operator-providers tbody tr')].map(row => row.textContent!.replace(/\s+/g, ' ').trim());
        assert.deepEqual(providers, [ 'ionity IONITY 04A2 a picture held in the configuration file' ]);

        // Nothing of them is a field.
        assert.equal(root.querySelector('#operator-shown input'), null);

    });

    it('saves the five fields - an emptied one taken away, the party id and the country in capitals, the station id as typed', async () => {

        const root = await opened();

        input(root, 'language').value   = '';
        input(root, 'partyId').value    = 'de*gef';
        input(root, 'country').value    = 'at';
        input(root, 'stationId').value  = 'AT*GEF*Wien-1';

        submit(root, '#operator-form');
        await until(() => /^Saved/.test(root.querySelector('#operator-form .form-notice')?.textContent ?? ''), 'the operator was not saved');

        assert.deepEqual(sent, { name: 'GraphDefined', language: null, partyId: 'DE*GEF', country: 'AT', stationId: 'AT*GEF*Wien-1' });
        assert.equal(input(root, 'stationId').value, 'AT*GEF*Wien-1');

        // Drawn again as the station took it.
        assert.equal(input(root, 'partyId').value, 'DE*GEF');
        assert.match(text(root), /Starts a charge on a ticket by itself, as DE\*GEF in AT\./);

    });

    it('keeps what is typed into a change the station refused, and says why', async () => {

        const root = await opened();

        refuseChanges = true;
        input(root, 'partyId').value = 'DEGEF';

        submit(root, '#operator-form');
        await until(() => (root.querySelector('#operator-form .form-error')?.textContent ?? '') !== '', 'the refusal was not said');

        assert.match(root.querySelector('#operator-form .form-error')!.textContent!, /party id such as/);
        assert.equal(input(root, 'partyId').value, 'DEGEF', 'what was typed went');

    });

    it('tells somebody who may only read it so, and lets them change nothing', async () => {

        const root = await opened({}, [ 'operator:read' ]);

        assert.match(root.querySelector('.notice')!.textContent!, /may look at who runs the station but not change it/);
        assert.equal(input(root, 'partyId').disabled, true);
        assert.equal(root.querySelector('#operator-form button[type="submit"]'), null);

    });

});
