using System;
using System.IO;
using System.Security.Authentication;
using JamesFrowen.SimpleWeb;

namespace PurrNet.Tests
{
    /// <summary>
    /// A self-signed certificate for 127.0.0.1, for a wss server a test runs on this machine. It secures nothing: its
    /// key is right here. In a file for as long as it is used, which is where the server reads one from.
    /// </summary>
    internal sealed class TestCertificate : IDisposable
    {
        const string Password = "test";

        // openssl req -x509 -newkey rsa:2048 -nodes -keyout key.pem -out cert.pem -days 36500 -subj "/CN=127.0.0.1"
        // openssl pkcs12 -export -certpbe PBE-SHA1-3DES -keypbe PBE-SHA1-3DES -macalg sha1 -inkey key.pem -in cert.pem
        // (3DES and SHA1 because Mono reads no newer kind)
        const string Pfx =
            "MIIJSQIBAzCCCQ8GCSqGSIb3DQEHAaCCCQAEggj8MIII+DCCA68GCSqGSIb3DQEHBqCCA6AwggOcAgEAMIIDlQYJKoZIhvcNAQcBMBwGCiqG" +
            "SIb3DQEMAQMwDgQIdV51Yd9eXX4CAggAgIIDaPPAi0AwnUzTQ8pQWyoRewrb/IhU1aJJ7Ck2dgqoaPHBSLKQDT5c9GunI1TPFBqjS0hXhdFD" +
            "oJO+0sg+bDq0Doggwk8f0fqc+ia3xGLKZ0v9wPL4V3A6MGQ3GgOsoSPqN4jHy/zs/oEop5oAqpYNWJ7658rFJZWr3EAsjgyvDLthDPZwsME1" +
            "NUq3IPrMR5xUzs7Bhur3dRU2J5CXJDgHTSUjP/RvPlyafr8nuy/SojqCEJG8B6faNCmj1czMPOxn2S+FBP0Z3YmriZk6S5maXjDdK00bQMIZ" +
            "v3d6EwjrGkZRNYjxb/oknu5o522JKU+1ptTRVRckJGUhv1sCaOePvYJPlBt0oFlY+J9tYaxEVz6ZSxfg7bUJ4rdMc7rhyGTsr3iazPmHj/l9" +
            "AuyX9eOYElckfixGLKITf4mHnIEDxi96ajiYHgP8zwf+wdGd2ZhOVGT2cK2E5WMBmQZPtd0e5nYRYUAHE3lpIXogB3m2byuyVpyMW+N2OCTE" +
            "w3eC53JhJ5d2p6GPdQXM2/PcTgvTKswmBPgnpf5bBtI3TOL1MWdu+PN6/M5EAsG/dAPYjWs1kuMbychH+mxdqUfGtVF2fh9PKoMUYhGtFh4P" +
            "oTa2mV4APJGRl/KgIdGcfK+WZp+vCyREAQFU0a5cJqxTGfcDJyJ5lG9Vxtn4T+dRDwdnhJbGA8DBK81Saa7YNrqt/HIWdnyRMx6HhDGQIUOU" +
            "h0GEe6CdHv5o/6Iu2WyJIiy9k/HJo5yxfRo9B2k2z6ldtXv3QwgV9tC8aoY2Srz9zbUKPHHNykK78k85kCHuCumQEFMNup8aqk7fTBc0ywMT" +
            "Rto4IHNSu80mNzyZ+xQnGr24tJypmiLe6hJmsvxSInMkECWDGICtzNxTk4PLQ19LT0f50Kdg1CoAin352dAISlnsd9sXnhgO773FsRSOYL/6" +
            "mUqWNgbWLdwlWzFWRSHkSYLzkeOtTjRKdZOJImCOImGK2lE6eZ1ofmO9ybx/ol1u+CQQ5QM25IyT2c/hRO+8pVCm0WQHhsgV/x2r72xZUgTp" +
            "RmEiUYADaXfU6jLTCbtsZAW/8Nsoe9U9ADpaUUrj9CFhnsSKK3nzB/QKT2d/i4zjMP9LPhkzesR+bxJP6gNh96fL0jvqHP/ed3HrtiQefWkr" +
            "z/BfRIfWLM5MMIIFQQYJKoZIhvcNAQcBoIIFMgSCBS4wggUqMIIFJgYLKoZIhvcNAQwKAQKgggTuMIIE6jAcBgoqhkiG9w0BDAEDMA4ECHvw" +
            "t4FAXAHzAgIIAASCBMiedcwOxKFNUaI0nnQM2xA00MdMjAw1NMGjYNwipXgbEvEK01ZXpMEtjqfSnIH41P0W6lP80y6e7F/QmFDKP+v9pkR/" +
            "9hYZnpWrFPSA2ccwxlKsDhipWmYnYX72q6NjLMVcYQT+DW7q4BcnxGgio8oEA7p8ztJbC6srC1+TTfbGWeQZ5R/EgMSp/RhpUwLoA3k30hZJ" +
            "up+ernB3EmwobolDJ8PI2TE5JxuxBajWZpY2yVWM5qIdixzPtfzcyyz6VsRxoO7DWZIFlM7VeMLMzmsq54M0R4J2s4BGwOV5EjCbX//2Bbho" +
            "vqVqQxjoxxHSTIK6JlsHk+J0iNhMb9E02/7PGZqUhNsqPQ2rrJ8APByOVRX88fjGQdCFuyhgRICrsa9rQEImQZxiz55CwnChYgB+NnfUyRJI" +
            "4ibIziXKApBDtsbkixMn51fDmcYnODIuj33BIWy/SpAnPVBgixKckgqiHQaUj4lKfpQaahRY8XiI1pls+GfXUsIBl3hcPLDlUD1XUYIEiugg" +
            "sHmHOOy2fghaVQMi/O8E9/2AWJWIfMM/PKs0QAJBeWGLl4J8jLTtys06TJjHzDINrDYEc4jn3dLPadRyy7osO4nhGfTuGte5n0wkie02JxVY" +
            "AF9FW93rdC0eACaThZImWkgwuOVLDzeNU4gCzGKw00ctAt6DFU4MplpJWX+NG6ETQpoW/Fx2W+IylNKMqbHCHuVIto1fECNQlF5syFljbuiA" +
            "siFFR+nHgxSuruASsR/7pGURtlaEU5K9LRUvASf5cnP357pgKld+vZ0F5LeNQtOA0/zDYT6uF5XsQgWpTdUtuYnOqQerzhLrtjLxttTv88zf" +
            "3c4dyDOPsQx5Amd7hlybLGu5/o3LzxajhiiRNxrBetM0eZ7DiQhM1/Edd7oqwoHFJ2HGgGo9bu/gSTc3Y15KQP+N6uVj5Oh/fxaHxtcMfjFQ" +
            "aiAI0pwTHmG4C/VDrMHeAMtgeOI3Gef3H4hNBNKRC8HrPAknnqxFVRX5JlZ9TNjabz4AzrQNUAF03x7y5dOuRcvFysv7SRySOD5EHXRmT39I" +
            "sBdIlL4vuGdWegY8ycXtJs6q3OKKlNltoLclzEUetqKeK9oA5E2f7McDGe0e2c5ERDl1V+Po0q5NwGrN/f2b9gPfSXv+L7FPm5NdDL6UlYXW" +
            "+nfSNX+oDW34I1xIFf+d3gu5F9gB3REhPIPcDG7ZxH40vXu8UEEheUpSwTDRi6XjNco2RsAOMqrOJt3jYIVlOglPVjK44ZG6f/hwTYgwvZbi" +
            "WC4GLQkFTryak0KeSjv7dgFE04vQlDIq2ldbu+Yed/Hlmc/JBfzI0ofhtOFoQ0Ek1HIRZi+PsuSeOKw5PiQbL2zQGuROm4InALoPLfKsyVZA" +
            "/khXga4MGIXpnpDJtbixIiCew5vVBbonA8s465of3ydTeff2elpnWnmhTLgvLQz1+tbKOW0HraTspmeVnGI6GYrmitOWGwW0qwkd4Wzqhrfv" +
            "O863lDipNeVT+jGxWXrKZ5e1Vvn97z0SgE/Qrdyk+Yb47cZuvd8SFCSpB1B/WU5LJgbH3beZABi2PFaqORqNamPDtPu9T4+Mq2nZq7YdNumb" +
            "Tez96koEiuGn8NHGJzVwl2DSZCr4x9wxJTAjBgkqhkiG9w0BCRUxFgQU7NnFyRvtGyvQAY3/OsSDFKvf1wwwMTAhMAkGBSsOAwIaBQAEFLvx" +
            "/yqRVKMfQk+XitAP5Ky7aqp9BAgn4kQIyH85swICCAA=";

        readonly string _path = Path.GetTempFileName();

        public SslConfig config => new SslConfig(true, _path, Password, SslProtocols.Tls12);

        public TestCertificate() => File.WriteAllBytes(_path, Convert.FromBase64String(Pfx));

        public void Dispose() => File.Delete(_path);
    }
}
