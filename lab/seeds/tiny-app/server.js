// A tiny application of the test bed: it answers on /health and says hello. It has a test and no pipeline on purpose.
const http = require('node:http');
const { greeting } = require('./greeting');

const server = http.createServer((request, response) => {
  response.writeHead(200, { 'Content-Type': 'text/plain' });
  response.end(request.url === '/health' ? 'ok' : greeting());
});

server.listen(process.env.PORT || 3000);
