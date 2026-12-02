const test = require('node:test');
const assert = require('node:assert');
const { greeting } = require('../greeting');

test('the application says hello, capitalised', () => {
  assert.strictEqual(greeting(), 'Hello from the tiny application');
});
