import { test } from 'node:test';
import assert from 'node:assert/strict';
import { JSDOM } from 'jsdom';
import { accessibleName, actionable, describe, elementKeys, errorMessage, isSensitive, named, pathOf, roleOf, stableId } from '../src/describe.ts';

const page = `<!doctype html><html><head><title>受注管理</title></head><body>
<header><nav aria-label="Main"><a href="/orders" id="nav-orders">Orders</a></nav></header>
<main>
  <section aria-label="Order">
    <form aria-label="Invoice" id="invoiceForm">
      <label for="amount">Amount</label><input id="amount" name="amount" value="1200" aria-invalid="false" aria-describedby="amount-err">
      <span id="amount-err">Amount must be greater than 0</span>
      <input type="password" id="pw" name="password" value="hunter2">
      <input id="cc" autocomplete="cc-number" value="4111111111111111">
      <input id="pin" name="user_pin">
      <input id="ship" name="shipping">
      <select id="customer"><option>ACME</option><option selected>Contoso</option></select>
      <button type="submit" id="issue"><span class="icon"></span><span>請求書発行</span></button>
      <input type="submit" value="Save draft">
      <div role="button" id=":r5:" aria-label="More">…</div>
    </form>
    <table aria-label="Lines"><tr><td>Customer secret 0312345678</td></tr></table>
  </section>
  <div role="alert" id="err"></div>
  <table id="t2"><thead><tr><th id="colh">Name</th><th>Qty</th></tr></thead><tbody><tr><th id="rh0">Kato</th><td>1</td></tr></tbody></table>
  <table id="grid"><tr><th id="h-name">Customer</th></tr><tr>
    <td><input type="checkbox" id="sel1" aria-labelledby="c1"></td><td id="c1">ACME Yamada</td>
    <td><label><input type="checkbox" id="sel2"> Contoso Sato</label></td>
    <td><a href="/customers/7" id="cust">Yamada Taro</a></td><td><input id="qty" aria-labelledby="h-name"></td></tr>
    <tr><th scope="row" id="rh">Yamada</th><td><input id="qty2" aria-labelledby="rh"></td><td><span role="rowheader" id="rh2">Sato</span><input id="qty3" aria-labelledby="rh2"></td></tr></table>
  <dialog open aria-labelledby="dlg-title"><h2 id="dlg-title">Delete order 48213 of ACME?</h2><button id="del">Delete</button></dialog>
</main></body></html>`;

const dom = new JSDOM(page);
const d = dom.window.document;
const $ = (sel: string) => d.querySelector(sel)!;

test('roles: explicit first, else implicit', () => {
  assert.equal(roleOf($('#issue')), 'button');
  assert.equal(roleOf($('#nav-orders')), 'link');
  assert.equal(roleOf($('#amount')), 'textbox');
  assert.equal(roleOf($('#customer')), 'combobox');
  assert.equal(roleOf($('#err')), 'alert');
  assert.equal(roleOf($('main')), 'main');
  assert.equal(roleOf($('td')), 'cell');
});

test('names come from labels; content only for roles named from content', () => {
  assert.equal(accessibleName($('#amount')), 'Amount');
  assert.equal(accessibleName($('#issue')), '請求書発行');
  assert.equal(accessibleName($('input[type=submit]')), 'Save draft');
  assert.equal(accessibleName($('td')), undefined); // page content is not a name
  assert.equal(accessibleName($('table')), 'Lines');
});

test('a click on the text inside a button is reported on the button', () => {
  const span = $('#issue span:last-child');
  assert.equal(actionable(span), $('#issue'));
  assert.equal(actionable($('td')), $('td')); // nothing actionable above: the target itself
});

test('the path is landmarks and named structure, outermost first', () => {
  assert.deepEqual(pathOf($('#issue')), [
    { role: 'main' },
    { role: 'region', name: 'Order', nameSource: 'label' },
    { role: 'form', name: 'Invoice', nameSource: 'label', id: 'invoiceForm' },
  ]);
  assert.deepEqual(pathOf($('#nav-orders')), [{ role: 'banner' }, { role: 'navigation', name: 'Main', nameSource: 'label' }]);
});

test('only stable ids are kept', () => {
  assert.equal(stableId('invoiceForm'), 'invoiceForm');
  assert.equal(stableId(':r5:'), undefined);
  assert.equal(stableId('row-48213'), undefined);
  assert.equal(stableId('ember1234'), undefined);
  assert.equal(stableId('x-3f2b8c1e9d4a'), undefined);
  assert.equal(describe($('[role=button]'), elementKeys()).id, undefined);
});

test('sensitive fields: password, cc-*, pin-like names; not "shipping"', () => {
  assert.ok(isSensitive($('#pw')));
  assert.ok(isSensitive($('#cc')));
  assert.ok(isSensitive($('#pin')));
  assert.ok(!isSensitive($('#ship')));
  assert.ok(!isSensitive($('#amount')));
});

test('a description never carries a value', () => {
  const keys = elementKeys();
  const a = describe($('#amount'), keys);
  assert.deepEqual(a, {
    key: 1, role: 'textbox', tag: 'input', type: 'text', id: 'amount', idCount: 1, name: 'Amount', nameSource: 'label',
    path: [{ role: 'main' }, { role: 'region', name: 'Order', nameSource: 'label' }, { role: 'form', name: 'Invoice', nameSource: 'label', id: 'invoiceForm' }],
  });
  assert.ok(!JSON.stringify(describe($('#pw'), keys)).includes('hunter2'));
  assert.equal(describe($('#pw'), keys).sensitive, true);
  assert.equal(describe($('#amount'), keys).key, 1); // stable per element
});

test('validation message from aria-describedby', () => {
  assert.equal(errorMessage($('#amount')), 'Amount must be greater than 0');
});

test('page data never becomes a name outside the value window', () => {
  assert.equal(accessibleName($('#sel1')), undefined);             // labelled by a data cell
  assert.equal(accessibleName($('#sel2')), undefined);             // label text in a data row
  assert.equal(accessibleName($('#cust')), undefined);             // a link's text is data
  assert.equal(accessibleName($('#nav-orders')), undefined);       // links stay unnamed without aria-label
  assert.equal(accessibleName($('#qty')), 'Customer');             // a column header is a label
  assert.equal(roleOf($('#rh')), 'rowheader');
  assert.equal(accessibleName($('#qty2')), undefined);             // a row header (th scope=row) is the record's data
  assert.equal(accessibleName($('#qty3')), undefined);             // so is role=rowheader
  assert.equal(accessibleName($('#qty2'), undefined, true), 'Yamada');
  assert.deepEqual(pathOf($('#del')).at(-1), { role: 'dialog' });  // the dialog's title is a heading: data
  assert.ok(!JSON.stringify(describe($('#cust'), elementKeys())).includes('Yamada'));
});

test('inside the value window the fuller names are used', () => {
  assert.equal(accessibleName($('#sel1'), undefined, true), 'ACME Yamada');
  assert.equal(accessibleName($('#sel2'), undefined, true), 'Contoso Sato');
  assert.equal(accessibleName($('#cust'), undefined, true), 'Yamada Taro');
  assert.equal(describe($('#del'), elementKeys(), true).path.at(-1)?.name, 'Delete order 48213 of ACME?');
});

test('a th without scope heading a body row is a row header; in thead a column header', () => {
  assert.equal(roleOf($('#rh0')), 'rowheader');
  assert.equal(roleOf($('#colh')), 'columnheader');
  assert.equal(roleOf($('#h-name')), 'columnheader'); // a header row without data cells
});

test('names carry their source: label always, content only inside the value window', () => {
  assert.deepEqual(named($('#amount')), { name: 'Amount', source: 'label' });
  assert.deepEqual(named($('#issue')), { name: '請求書発行', source: 'label' }); // a button's caption is UI text
  assert.equal(named($('#cust')), undefined);
  assert.deepEqual(named($('#cust'), undefined, true), { name: 'Yamada Taro', source: 'content' });
  assert.equal(describe($('#cust'), elementKeys(), true).nameSource, 'content');
  assert.equal(describe($('#del'), elementKeys(), true).path.at(-1)?.nameSource, 'content');
});

test('stable ids: shared cases with the recorder (DomIds.cs, also applied to UIA ids in Chromium browsers)', async () => {
  const { readFileSync } = await import('node:fs');
  const cases = JSON.parse(readFileSync(new URL('./vectors/ids.json', import.meta.url), 'utf8')) as { id: string; stable: boolean }[];
  for (const c of cases) assert.equal(stableId(c.id) !== undefined, c.stable, c.id);
});
