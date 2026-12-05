using System.Net;
using TokenGauge.Apple;

namespace Orbit.Tests;

/// <summary>The 6-digit code: an SMS code Apple sent on its own must pass even without the "Enviar SMS" click.</summary>
public static class AppleCodeTests
{
    const string Account = """{"dsInfo":{"dsid":"1","hsaVersion":2},"hsaTrustedBrowser":true,"webservices":{"findme":{"url":"https://fmip.example"}}}""";

    static (ICloudClient Client, FakeHttp Http) Make(bool deviceOk, bool phoneOk)
    {
        var http = new FakeHttp()
            .On("POST", "/verify/trusteddevice/securitycode", "{}", deviceOk ? HttpStatusCode.NoContent : HttpStatusCode.BadRequest)
            .On("POST", "/verify/phone/securitycode", "{}", phoneOk ? HttpStatusCode.OK : HttpStatusCode.BadRequest)
            .On("GET", "/2sv/trust", "{}")
            .On("POST", "/accountLogin", Account);
        var state = new ICloudState { ClientId = "x", AccountName = "a", SessionToken = "s", AccountCountry = "BRA" };
        return (new ICloudClient(state, http), http);
    }

    public static void Run()
    {
        Console.WriteLine("Código da Apple");

        var (c1, h1) = Make(deviceOk: false, phoneOk: true);
        Check.That(c1.VerifyCodeAsync("442285", null, default, fallbackPhoneId: 1).GetAwaiter().GetResult(),
            "SMS automático (sem clicar em Enviar SMS) é aceito pelo telefone");
        Check.That(h1.Sent("POST", "/verify/phone/securitycode").Single().Contains("\"id\":1"), "tentou o telefone certo");

        var (c2, h2) = Make(deviceOk: true, phoneOk: false);
        Check.That(c2.VerifyCodeAsync("442285", null, default, fallbackPhoneId: 1).GetAwaiter().GetResult(), "aviso no aparelho continua funcionando");
        Check.Eq(h2.Sent("POST", "/verify/phone/securitycode").Count, 0, "aparelho aceitou: não tenta o telefone");

        var (c3, _) = Make(deviceOk: true, phoneOk: false);
        Check.That(c3.VerifyCodeAsync("442285", 1, default).GetAwaiter().GetResult(), "pediu SMS mas digitou o código do aparelho");

        var (c4, h4) = Make(deviceOk: false, phoneOk: false);
        try { c4.VerifyCodeAsync("000000", null, default, fallbackPhoneId: 1).GetAwaiter().GetResult(); Check.That(false, "código errado deveria falhar"); }
        catch (AppleException ex) { Check.Eq(ex.Kind, AppleError.WrongCode, "código errado: avisa código incorreto"); }
        Check.Eq(h4.Requests.Count(r => r.Url.Contains("securitycode")), 2, "código errado: só 2 tentativas, sem insistir");
    }
}
