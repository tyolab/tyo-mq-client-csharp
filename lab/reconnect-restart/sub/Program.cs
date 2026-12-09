// Lab subscriber: mirrors the datacollector's command channel (Program.cs: new Subscriber(app_id, host, port); register();
// subscribe(server_id, "data-command", action)). args: host port
var host = args.Length > 0 ? args[0] : "127.0.0.1";
var port = args.Length > 1 ? int.Parse(args[1]) : 17352;
int count = 0;
var sub = new TYO_MQ_CLIENT.Subscriber("tyosis-data101-lab", host, port);
sub.register();
Action<string> action = (msg) => { Interlocked.Increment(ref count); };
sub.subscribe("lab-node-producer", "data-command", action);
while (true) {
    Thread.Sleep(1000);
    Console.WriteLine($"SUBRX {DateTime.Now:HH:mm:ss} count={Interlocked.Exchange(ref count, 0)} connected={sub.connected}");
}
