import { button, el } from './ui.js';

const numeric = new Set(['Int', 'Int64', 'Float', 'Double', 'Decimal']);
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);

function matches(value, type, enums) {
  if (type.endsWith('?')) return value == null || matches(value, type.slice(0, -1), enums);
  if (type === 'Int') return Number.isInteger(value) && value >= -2147483648 && value <= 2147483647;
  if (type === 'Int64') return Number.isSafeInteger(value);
  if (numeric.has(type)) return Number.isFinite(value);
  if (type === 'Bool') return typeof value === 'boolean';
  if (type === 'Timestamp') return typeof value === 'string' && Number.isFinite(Date.parse(value));
  if (type.startsWith('Map<')) return object(value);
  const collection = /^(List|Set)<(.+)>$/.exec(type);
  if (collection) return Array.isArray(value) && value.every(item => matches(item, collection[2], enums)) &&
    (collection[1] !== 'Set' || new Set(value.map(item => JSON.stringify(item))).size === value.length);
  if (enums.has(type)) return enums.get(type).includes(value);
  return typeof value === 'string';
}

function fieldEditor(field, value, enums, automatic) {
  const { name, typeName } = field;
  const type = typeName.replace(/\?$/, '');
  const optional = type !== typeName;
  const choices = type === 'Bool' ? ['true', 'false'] : enums.get(type);
  const structured = /^(List|Set|Map)</.test(type);
  const input = el(choices ? 'select' : structured || type === 'Str' ? 'textarea' : 'input');
  input.setAttribute('aria-label', name);
  if (choices) {
    input.append(new Option(optional ? 'Not set' : 'Choose…', ''), ...choices.map(item => new Option(item, item)));
  } else if (numeric.has(type)) {
    input.type = 'number';
    input.step = type === 'Int' || type === 'Int64' ? '1' : 'any';
    if (type === 'Int') {
      input.min = '-2147483648';
      input.max = '2147483647';
    }
  } else if (structured || type === 'Str') {
    input.rows = 2;
    if (structured) input.placeholder = type.startsWith('Map<') ? 'JSON object' : 'JSON array';
  } else if (automatic) input.placeholder = 'Generate on send';
  else if (type === 'Timestamp') input.placeholder = 'ISO 8601 date and time';
  input.value = value == null ? '' : structured ? JSON.stringify(value) : String(value);
  input.required = !optional && !automatic;
  const hint = [type, automatic ? 'Auto' : optional ? 'Optional' : ''].filter(Boolean).join(' · ');
  const label = el('label', '', el('span', 'mc-field-name', name, el('small', '', hint)), input);
  function read() {
    if (input.validity?.badInput) throw new Error(`${name} needs a number.`);
    if (input.value === '') return value === null && optional ? null : undefined;
    if (numeric.has(type)) return Number(input.value);
    if (type === 'Bool') return input.value === 'true';
    if (!structured) return input.value;
    try { return JSON.parse(input.value); }
    catch { throw new Error(`${name} needs valid JSON.`); }
  }
  return { label, read };
}

export function payloadEditor(fields, enums, initial, report) {
  const autoId = fields?.find(field => field.typeName === 'Id')?.name;
  const body = el('div', 'stack mc-fields');
  const raw = el('textarea');
  raw.rows = 8;
  raw.spellcheck = false;
  raw.setAttribute('aria-label', 'Payload JSON');
  let editors, base;

  function showFields(payload) {
    base = payload;
    editors = fields.map(field => fieldEditor(field, payload[field.name], enums, field.name === autoId));
    body.replaceChildren(...editors.map(editor => editor.label));
    if (!fields.length) body.append(el('small', '', 'No fields required.'));
  }
  function showJson(payload) {
    editors = null;
    raw.value = JSON.stringify(payload, null, 2);
    body.replaceChildren(raw);
  }
  function read() {
    if (!editors) {
      const payload = JSON.parse(raw.value);
      if (!object(payload)) throw new Error('Payload must be a JSON object.');
      return payload;
    }
    const payload = { ...base };
    fields.forEach(({ name }, i) => {
      const value = editors[i].read();
      if (value === undefined) delete payload[name];
      else payload[name] = value;
    });
    return payload;
  }
  function validate(payload, partial) {
    for (const { name, typeName } of fields ?? []) {
      const value = Object.hasOwn(payload, name) ? payload[name] : undefined;
      if (value === undefined && (partial || name === autoId || typeName.endsWith('?'))) continue;
      if (!matches(value, typeName, enums)) throw new Error(`${name} must be ${typeName}.`);
    }
  }
  const toggle = fields && button('Edit JSON', () => {
    try {
      const payload = read();
      validate(payload, true);
      if (editors) showJson(payload);
      else showFields(payload);
      toggle.textContent = editors ? 'Edit JSON' : 'Use fields';
      report('');
    } catch (error) { report(error.message); }
  });
  if (fields) showFields(initial);
  else showJson(initial);
  return {
    panel: el('div', 'stack mc-payload', el('div', 'row', el('h3', '', 'Payload'), toggle), body),
    value(correlationId) {
      const payload = read();
      const id = payload[autoId];
      if (autoId && (id == null || (typeof id === 'string' && !id.trim()))) payload[autoId] = correlationId;
      validate(payload, false);
      return payload;
    },
  };
}
