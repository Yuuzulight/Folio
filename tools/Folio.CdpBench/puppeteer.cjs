const puppeteer = require('puppeteer-core');
const { spawn } = require('node:child_process');
const assert = require('node:assert/strict');
const server = require('node:http').createServer((req, res) => {
  res.writeHead(200, {'Content-Type': 'text/html'});
  res.end('<html><body><h1>Welcome</h1></body></html>');
});

server.listen(0, '127.0.0.1', async () => {
  const host = spawn(process.argv[2], ['--remote-debugging-port=0', '--allow-private-network'],
    {env: {...process.env, FOLIO_GPU_WORKER: '0'}});
  const timeout = setTimeout(() => host.kill(), 12000);
  try {
    const [line] = await require('node:events').once(host.stderr, 'data');
    const browser = await puppeteer.connect({browserWSEndpoint: line.toString().trim().split(' ').pop(),
      defaultViewport: {width:1280, height:720}, protocolTimeout:5000});
    const page = await browser.newPage();
    await page.goto('http://127.0.0.1:' + server.address().port, {timeout:5000});
    assert.equal(await page.evaluate(() => document.querySelector('h1').textContent), 'Welcome');
    const png = Buffer.from(await page.screenshot());
    assert.equal(png.readUInt32BE(16), 1280);
    assert.equal(png.readUInt32BE(20), 720);
    await page.close();
    await browser.close();
    console.log('Puppeteer smoke passed');
  } finally {
    clearTimeout(timeout);
    host.kill();
    server.close();
  }
});
