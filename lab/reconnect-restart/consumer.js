// Lab consumer: Node client 0.2.4, mimics a tyostocks server consumer with many tyosis-data events.
process.env.TYO_MQ_HOST = process.argv[2] || '127.0.0.1';
process.env.TYO_MQ_PORT = process.argv[3] || '17999';
const { Subscriber } = require('/data/tyolab/node/tyo-mq-client');
const sub = new Subscriber('tyostocks-server-consumer-lab');
let count = 0, last = null, shown = false;
function onQuote(data) {
    count++;
    try {
        if (!shown) { shown = true; console.log('FIRST', JSON.stringify(data).slice(0, 160)); }
        let m = data && data.message !== undefined ? data.message : data;
        if (typeof m === 'string') m = JSON.parse(m);
        last = m && m.seq !== undefined ? m.seq : '?';
    } catch (e) { last = '?'; }
}
sub.connect(function () {
  console.log('CONNECTED');
  sub.subscribe(sub, 'tyosis-data', 'quote', onQuote);
  ['price','broker','new_order','position_update','closed_order','depth','levels','news','poll','pull','scan','trigger','whatif','opens','forecast','depth_record','depth_exchanges','news_providers','opt_close','opt_positions','opt_trade','opt_value','opt_vertical','plan_option','scan_params']
    .forEach(ev => sub.subscribe(sub, 'tyosis-data', ev, function () {}));
});
setInterval(() => { const t = new Date().toTimeString().slice(0, 8); console.log(`RX ${t} count=${count} lastSeq=${last}`); count = 0; }, 1000);
