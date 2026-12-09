// Lab producer: Node client, a tyostocks server sending data-command frames every 100 ms. args: host port
process.env.TYO_MQ_HOST = process.argv[2] || '127.0.0.1';
process.env.TYO_MQ_PORT = process.argv[3] || '17999';
const { Publisher } = require('/data/tyolab/node/tyo-mq-client');
const p = new Publisher('lab-node-producer');
let seq = 0;
p.connect(function () { console.log('PRODUCER CONNECTED'); });
// the message is a STRING, as the servers send it (the 0.2.2 client cannot parse an object message)
setInterval(() => { try { p.produce('data-command', 'subscribe CBA:asx ' + (++seq)); } catch (e) { } }, 100);
