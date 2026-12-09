// Lab publisher: mirrors the datacollector's use of the 0.2.2 client.
// args: host port [intervalMs]
var host = args.Length > 0 ? args[0] : "127.0.0.1";
var port = args.Length > 1 ? int.Parse(args[1]) : 17352;
var every = args.Length > 2 ? int.Parse(args[2]) : 20;
var pub = new TYO_MQ_CLIENT.Publisher("tyosis-data", "quote", host, port);
pub.debug = args.Length > 3 && args[3] == "debug";
pub.register();
Console.WriteLine($"[pub] registered against {host}:{port}, producing every {every} ms");
long seq = 0;
while (true) {
    seq++;
    var json = "{\\\"seq\\\": " + seq + ", \\\"t\\\": " + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "}";
    try { pub.produce(json, "quote"); }
    catch (Exception e) { Console.WriteLine($"[pub] produce threw at seq {seq}: {e.GetType().Name}: {e.Message}"); }
    if (seq % 250 == 0) Console.WriteLine($"[pub] sent seq {seq} connected={pub.connected}");
    Thread.Sleep(every);
}
