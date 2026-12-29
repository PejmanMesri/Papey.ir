using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Papey.Models;
using Papey.Services;

int checks=0;void Check(bool ok,string name){if(!ok)throw new Exception(name);checks++;Console.WriteLine("PASS: "+name);}
const string merchant="12dcf31b-48c6-427c-bb90-36440eeae702";
var authority="A"+new string('0',28)+"wwOGYpd";
Dictionary<string,string?> Settings(bool sandbox=false)=>new(){["ZARINPAL_MERCHANT_ID"]=merchant,["ZARINPAL_SANDBOX"]=sandbox.ToString(),["ZARINPAL_CALLBACK_URL"]="https://papey.ir/payment/callback"};
ZarinpalService Service(FakeHttp handler,Dictionary<string,string?>? settings=null)=>new(new ConfigurationBuilder().AddInMemoryCollection(settings??Settings()).Build(),NullLogger<ZarinpalService>.Instance,new HttpClient(handler));
var fake=new FakeHttp();var service=Service(fake);
Check(service.IsConfigured&&!service.IsSandbox&&service.GatewayBase=="https://payment.zarinpal.com","Production configuration uses official live endpoint");
fake.Json=JsonSerializer.Serialize(new{data=new{code=100,authority},errors=Array.Empty<string>()});var request=await service.RequestPaymentAsync(1250000,"Order PY-TEST");Check(request.Success&&request.Authority==authority&&request.PaymentUrl=="https://payment.zarinpal.com/pg/StartPay/"+authority,"Successful production request yields safe StartPay URL");
using(var doc=JsonDocument.Parse(fake.Body!)){Check(doc.RootElement.GetProperty("amount").GetInt64()==1250000&&doc.RootElement.GetProperty("currency").GetString()=="IRR","Request sends integer rial amount and explicit currency");Check(doc.RootElement.GetProperty("callback_url").GetString()=="https://papey.ir/payment/callback","Callback uses the production HTTPS domain");}
Check(fake.Url=="https://payment.zarinpal.com/pg/v4/payment/request.json","Request calls the official v4 endpoint");
Check(ZarinpalService.ToRials(125000m)==1250000&&ZarinpalService.ToRials(.1m)==1,"Toman-to-rial conversion is exact");
foreach(var invalid in new[]{0m,-1m,.01m,decimal.MaxValue}){bool rejected=false;try{ZarinpalService.ToRials(invalid);}catch(Exception ex)when(ex is ArgumentOutOfRangeException or OverflowException){rejected=true;}Check(rejected,"Invalid or overflowing payment amount rejected");}
foreach(var code in new[]{100,101}){fake.Json=$$"""{"data":{"code":{{code}},"ref_id":123456789},"errors":[]}""";var verify=await service.VerifyPaymentAsync(authority,1250000);Check(verify.Success&&verify.RefId==123456789,$"Verification code {code} preserves payment tracking reference");Check(fake.Url=="https://payment.zarinpal.com/pg/v4/payment/verify.json","Verification uses official live endpoint");}
fake.Json="{\"data\":[],\"errors\":{\"code\":-9,\"message\":\"private provider details\"}}";var failure=await service.RequestPaymentAsync(1000,"Test");Check(!failure.Success&&failure.Error!.Contains("-9")&&!failure.Error.Contains("private"),"Provider error object is parsed without exposing raw details");
Check(!(await service.VerifyPaymentAsync(authority,1000)).Success,"Provider verification rejection cannot confirm a sale");
foreach(var body in new[]{"{}","{\"data\":[],\"errors\":[]}","<html>Unavailable</html>","{\"data\":{\"code\":100,\"ref_id\":0},\"errors\":[]}"}){fake.Json=body;Check(!(await service.VerifyPaymentAsync(authority,1000)).Success,"Malformed or zero-reference result cannot confirm payment");}
fake.Json="{\"data\":{\"code\":100,\"authority\":\"https://malicious.example/\"},\"errors\":[]}";Check(!(await service.RequestPaymentAsync(1000,"Test")).Success,"Gateway cannot inject a redirect URL as an authority");
fake.Json=$$"""{"data":{"code":100,"authority":"{{authority}}"},"errors":[]}""";fake.Status=HttpStatusCode.InternalServerError;Check(!(await service.RequestPaymentAsync(1000,"Test")).Success,"HTTP failure cannot masquerade as successful request");fake.Status=HttpStatusCode.OK;
var calls=fake.Calls;Check(!(await service.VerifyPaymentAsync("",1000)).Success&&!(await service.VerifyPaymentAsync("../../anything",1000)).Success&&fake.Calls==calls,"Invalid callback authorities never contact provider");
Check(!(await service.RequestPaymentAsync(0,"Test")).Success&&fake.Calls==calls,"Nonpositive request never contacts provider");
var empty=Settings();empty["ZARINPAL_MERCHANT_ID"]=Guid.Empty.ToString();Check(!Service(fake,empty).IsConfigured&&!(await Service(fake,empty).RequestPaymentAsync(1000,"Test")).Success,"Missing production merchant fails closed");
var unsafeCallback=Settings();unsafeCallback["ZARINPAL_CALLBACK_URL"]="http://papey.ir/payment/callback";Check(!Service(fake,unsafeCallback).IsConfigured,"Production callback requires HTTPS");
var sandbox=Service(fake,Settings(true));Check(sandbox.IsSandbox&&sandbox.GatewayBase=="https://sandbox.zarinpal.com","Sandbox remains isolated from production");
fake.Json=JsonSerializer.Serialize(new{data=new{code=100,message="Reversed"},errors=Array.Empty<string>()});
var reverse=await service.ReversePaymentAsync(authority);
Check(reverse.Success&&fake.Url=="https://payment.zarinpal.com/pg/v4/payment/reverse.json","Successful reverse calls official Zarinpal reverse endpoint");
using(var doc=JsonDocument.Parse(fake.Body!)){Check(doc.RootElement.GetProperty("merchant_id").GetString()==merchant&&doc.RootElement.GetProperty("authority").GetString()==authority,"Reverse sends merchant and transaction authority");}
var sandboxReverse=await sandbox.ReversePaymentAsync(authority);
Check(sandboxReverse.Success&&fake.Url=="https://sandbox.zarinpal.com/pg/v4/payment/reverse.json","Sandbox reverse stays on isolated sandbox endpoint");
foreach(var (code,expected) in new[]{(-60,"بانک"),(-61,"قابل بازگشت نیست"),(-62,"آی‌پی"),(-63,"۳۰ دقیقه")}){
 fake.Json="{\"data\":{},\"errors\":{\"code\":"+code+",\"message\":\"private provider details\"}}";
 var rejectedReverse=await service.ReversePaymentAsync(authority);
 Check(!rejectedReverse.Success&&rejectedReverse.Error!.Contains(expected)&&!rejectedReverse.Error.Contains("private"),$"Zarinpal reverse error {code} is explained without exposing provider details");
}
fake.Json=$$"""{"data":{"code":100,"message":"Reversed"},"errors":[]}""";fake.Status=HttpStatusCode.InternalServerError;
Check(!(await service.ReversePaymentAsync(authority)).Success,"HTTP failure cannot masquerade as successful reverse");fake.Status=HttpStatusCode.OK;
var callsBeforeReverseInvalid=fake.Calls;
Check(!(await service.ReversePaymentAsync("")).Success&&!(await service.ReversePaymentAsync("../../anything")).Success&&fake.Calls==callsBeforeReverseInvalid,"Invalid reverse authorities never contact provider");
var zarinpalPaidOrder=new Order{OrderNumber="PY-Z",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority=authority,PaidAt=DateTime.UtcNow,Status=OrderStatus.Paid};
Check(OrderCancellationService.CanCancel(zarinpalPaidOrder)&&OrderCancellationService.ZarinpalAuthority(zarinpalPaidOrder)==authority,"Paid Zarinpal order is eligible for admin cancellation");
var zarinpalTestOrder=new Order{OrderNumber="PT-CANCEL",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority="test:"+authority,PaidAt=DateTime.UtcNow,Status=OrderStatus.Paid};
Check(OrderCancellationService.CanCancel(zarinpalTestOrder)&&OrderCancellationService.ZarinpalAuthority(zarinpalTestOrder)==authority,"Zarinpal payment-test order strips its test authority prefix");
var digiPaidOrder=new Order{OrderNumber="PY-D",PaymentMethod=PaymentMethods.DigiPay,PaymentAuthority=DigiPayService.CheckoutAuthority("DGP"),PaidAt=DateTime.UtcNow,Status=OrderStatus.Paid};
Check(!OrderCancellationService.CanCancel(digiPaidOrder)&&OrderCancellationService.ZarinpalAuthority(digiPaidOrder) is null,"Admin cancellation is limited to Zarinpal orders");
var unpaidZarinpalOrder=new Order{OrderNumber="PY-U",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority=authority,Status=OrderStatus.Pending};
var cancelledZarinpalOrder=new Order{OrderNumber="PY-C",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority=authority,PaidAt=DateTime.UtcNow,Status=OrderStatus.Cancelled};
var invalidAuthorityOrder=new Order{OrderNumber="PY-BAD",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority="invalid",PaidAt=DateTime.UtcNow,Status=OrderStatus.Paid};
Check(!OrderCancellationService.CanCancel(unpaidZarinpalOrder)&&!OrderCancellationService.CanCancel(cancelledZarinpalOrder)&&!OrderCancellationService.CanCancel(invalidAuthorityOrder),"Unpaid, already cancelled and invalid-authority Zarinpal orders are not cancellation targets");
var processingZarinpalOrder=new Order{OrderNumber="PY-P",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority=authority,PaidAt=DateTime.UtcNow,Status=OrderStatus.Processing};
var shippedZarinpalOrder=new Order{OrderNumber="PY-S",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority=authority,PaidAt=DateTime.UtcNow,Status=OrderStatus.Shipped};
var deliveredZarinpalOrder=new Order{OrderNumber="PY-DL",PaymentMethod=PaymentMethods.Zarinpal,PaymentAuthority=authority,PaidAt=DateTime.UtcNow,Status=OrderStatus.Delivered};
Check(!OrderCancellationService.CanCancel(processingZarinpalOrder)&&!OrderCancellationService.CanCancel(shippedZarinpalOrder)&&!OrderCancellationService.CanCancel(deliveredZarinpalOrder),"Only paid-status Zarinpal orders are cancellation targets");
fake.Timeout=true;Check(!(await service.RequestPaymentAsync(1000,"Test")).Success&&!(await service.VerifyPaymentAsync(authority,1000)).Success&&!(await service.ReversePaymentAsync(authority)).Success,"Network timeouts cannot confirm payment, reverse or leak exception details");
Dictionary<string,string?> DigiSettings()=>new(){["DIGIPAY_ENABLED"]="true",["DIGIPAY_USERNAME"]="merchant-user",["DIGIPAY_PASSWORD"]="merchant-pass",["DIGIPAY_CLIENT_ID"]="client-id",["DIGIPAY_CLIENT_SECRET"]="client-secret"};
DigiPayService Digi(DigiPayFakeHttp handler,Dictionary<string,string?>? settings=null)=>new(new ConfigurationBuilder().AddInMemoryCollection(settings??DigiSettings()).Build(),NullLogger<DigiPayService>.Instance,new HttpClient(handler));
const string digiCallback="https://papey.ir/payment/digipay/callback";
var digiDisabledSettings=DigiSettings();digiDisabledSettings["DIGIPAY_ENABLED"]="false";var digiDisabledFake=new DigiPayFakeHttp();var digiDisabled=Digi(digiDisabledFake,digiDisabledSettings);
Check(!digiDisabled.IsConfigured&&!(await digiDisabled.RequestAsync(250000,"09121234567","PY-DISABLED",digiCallback,"42")).Success&&digiDisabledFake.Requests.Count==0,"Disabled DigiPay fails closed without contacting provider");
var digiFake=new DigiPayFakeHttp();
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"access_token":"token-1","refresh_token":"refresh-1","expires_in":3600}"""));
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"result":{"status":0},"redirectUrl":"https://gateway.example/pay/abc"}"""));
var digi=Digi(digiFake);
var digiRequest=await digi.RequestAsync(250000,"09121234567","PY-TEST-123",digiCallback,"42",brand:"Papey",categoryId:"7");
Check(digiRequest.Success&&digiRequest.Authority=="PY-TEST-123"&&digiRequest.PaymentUrl=="https://gateway.example/pay/abc","DigiPay ticket returns providerId and safe HTTPS redirect");
Check(digiFake.Requests.Count==2&&digiFake.Requests[0].Url=="https://api.mydigipay.com/digipay/api/oauth/token"&&digiFake.Requests[0].Auth!.StartsWith("Basic "),"DigiPay authenticates with OAuth password grant");
Check(digiFake.Requests[1].Url=="https://api.mydigipay.com/digipay/api/tickets/business?type=11"&&digiFake.Requests[1].Auth=="Bearer token-1"&&digiFake.Requests[1].Agent=="WEB","DigiPay ticket uses bearer token, agent header and type 11");
using(var digiTicket=JsonDocument.Parse(digiFake.Requests[1].Body!)){var item=digiTicket.RootElement.GetProperty("basketDetailsDto").GetProperty("items")[0];Check(digiTicket.RootElement.GetProperty("amount").GetInt64()==250000&&item.GetProperty("productCode").GetString()=="42"&&item.GetProperty("count").GetInt32()==1&&item.GetProperty("categoryId").GetString()=="7"&&item.GetProperty("brand").GetString()=="Papey","DigiPay ticket sends order amount and basket item details");}
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"result":{"status":0},"redirectUrl":"https://gateway.example/pay/multi"}"""));
var digiMulti=await digi.RequestAsync(500000,"09121234567","PY-MULTI",digiCallback,new[]{new DigiPayBasketItem("10",Count:2,CategoryId:"3"),new DigiPayBasketItem("11",Count:1)});
Check(digiMulti.Success&&digiFake.Requests.Count==3&&digiFake.Requests[2].Auth=="Bearer token-1","DigiPay reuses its cached OAuth token and supports multiple basket items");
using(var digiMultiDoc=JsonDocument.Parse(digiFake.Requests[2].Body!)){var items=digiMultiDoc.RootElement.GetProperty("basketDetailsDto").GetProperty("items");Check(items.GetArrayLength()==2&&items[0].GetProperty("count").GetInt32()==2&&items[1].GetProperty("categoryId").GetString()=="0","DigiPay sends each order item with quantity and category fallback");}
var digiCallsBefore=digiFake.Requests.Count;
Check(!(await digi.RequestAsync(500000,"09121234567","PY-BAD",digiCallback,Array.Empty<DigiPayBasketItem>())).Success&&digiFake.Requests.Count==digiCallsBefore,"DigiPay rejects empty baskets before contacting provider");
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"result":{"status":5,"message":"ticket rejected"},"redirectUrl":"https://gateway.example/pay/bad"}"""));
Check(!(await digi.RequestAsync(250000,"09121234567","PY-REJECT",digiCallback,"42")).Success,"DigiPay non-success ticket status cannot redirect payment");
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"result":{"status":0},"trackingCode":"TRK-123","providerId":"PY-TEST-123","amount":250000}"""));
var digiVerify=await digi.VerifyAsync("TRK-123","PY-TEST-123",11,250000);
Check(digiVerify.Success&&digiVerify.TrackingCode=="TRK-123","DigiPay verify succeeds only with matching tracking code, providerId and amount");
Check(digiFake.Requests[^1].Url=="https://api.mydigipay.com/digipay/api/purchases/verify?type=11"&&digiFake.Requests[^1].Body!.Contains("TRK-123")&&digiFake.Requests[^1].Body!.Contains("PY-TEST-123"),"DigiPay verify sends callback tracking code and providerId");
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"result":{"status":0},"trackingCode":"TRK-123","providerId":"OTHER","amount":250000}"""));
Check(!(await digi.VerifyAsync("TRK-123","PY-TEST-123",11,250000)).Success,"DigiPay verify mismatch cannot confirm payment");
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"result":{"status":0},"trackingCode":"TRK-123","providerId":"PY-TEST-123","amount":999}"""));
Check(!(await digi.VerifyAsync("TRK-123","PY-TEST-123",11,250000)).Success,"DigiPay verify amount mismatch cannot confirm payment");
var verifyCallsBefore=digiFake.Requests.Count;
digiFake.Responses.Enqueue((HttpStatusCode.OK,"""{"result":{"status":5,"message":"not paid"}}"""));
Check(!(await digi.VerifyAsync("TRK-123","PY-TEST-123",11,250000)).Success&&digiFake.Requests.Count==verifyCallsBefore+1,"DigiPay definitive verify failure is not retried as success");
var digiUnauthorizedFake=new DigiPayFakeHttp();digiUnauthorizedFake.Responses.Enqueue((HttpStatusCode.Unauthorized,"""{"error":"invalid_client"}"""));
var digiUnauthorized=await Digi(digiUnauthorizedFake).RequestAsync(250000,"09121234567","PY-AUTH",digiCallback,"42");
Check(!digiUnauthorized.Success&&digiUnauthorized.Error!.Contains("invalid_client")&&digiUnauthorizedFake.Requests.Count==1,"DigiPay OAuth 401 prevents ticket creation and reports auth failure");
var digiGenericUnauthorizedFake=new DigiPayFakeHttp();digiGenericUnauthorizedFake.Responses.Enqueue((HttpStatusCode.Unauthorized,"""{"error":"Unauthorized","status":401}"""));
var digiGenericUnauthorized=await Digi(digiGenericUnauthorizedFake).RequestAsync(250000,"09121234567","PY-AUTH-2",digiCallback,"42");
Check(!digiGenericUnauthorized.Success&&digiGenericUnauthorized.Error!.Contains("Client ID/Secret")&&!digiGenericUnauthorized.Error!.EndsWith("Unauthorized"),"DigiPay generic 401 reports actionable credentials hint");
var digiCallbackConfig=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["PAYMENT_TEST_ORIGIN"]="https://papey.ir"}).Build();
Check(PaymentTestEndpoints.DigiPayCallback(digiCallbackConfig)=="https://papey.ir/payment/digipay/callback","DigiPay callback URL remains pinned to the HTTPS callback path");
var a=new DefaultHttpContext();CartIdentity.Ensure(a,true);var b=new DefaultHttpContext();CartIdentity.Ensure(b,true);Check((string)a.Items[CartIdentity.ItemKey]!!=(string)b.Items[CartIdentity.ItemKey]!,"Separate visitors receive distinct private basket identifiers");Check(a.Response.Headers.SetCookie.ToString().Contains("httponly")&&a.Response.Headers.SetCookie.ToString().Contains("secure"),"Basket identity cookie is HttpOnly and Secure in production");
Check(!CartIdentity.Valid("papey:cart")&&!CartIdentity.Valid(Guid.Empty.ToString("N")),"Invalid and empty basket identities rejected");
Console.WriteLine($"{checks} payment configuration and protocol checks passed; no real provider requests.");
sealed class FakeHttp:HttpMessageHandler{public string Json="{}";public string? Body,Url;public bool Timeout;public int Calls;public HttpStatusCode Status=HttpStatusCode.OK;protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){Calls++;Body=await request.Content!.ReadAsStringAsync(ct);Url=request.RequestUri!.ToString();if(Timeout)throw new TaskCanceledException();return new(Status){Content=new StringContent(Json)};}}
sealed class DigiPayFakeHttp:HttpMessageHandler{public List<(string Url,string? Body,string? Auth,string? Agent)> Requests=new();public Queue<(HttpStatusCode Status,string Json)> Responses=new();protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){var body=request.Content is null?null:await request.Content.ReadAsStringAsync(ct);Requests.Add((request.RequestUri!.ToString(),body,request.Headers.Authorization?.ToString(),request.Headers.TryGetValues("Agent",out var agent)?agent.FirstOrDefault():null));HttpStatusCode status;string json;if(Responses.Count>0){var next=Responses.Dequeue();status=next.Status;json=next.Json;}else{status=HttpStatusCode.OK;json="{}";}return new HttpResponseMessage(status){Content=new StringContent(json,Encoding.UTF8,"application/json")};}}
