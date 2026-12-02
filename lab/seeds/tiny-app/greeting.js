// What the tiny application says: apart from the server so that a test can read it
const _ = require('lodash');

module.exports = { greeting: () => _.capitalize('hello from the tiny application') };
