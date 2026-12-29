using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Papey.Data;
using Papey.Models;
using Papey.Services;
int checks=0;void Check(bool ok,string name){if(!ok)throw new Exception(name);checks++;Console.WriteLine("PASS: "+name);}
var source=new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PAPEY_TEST_CONNECTION")??throw new Exception("Disposable test DB required")){Pooling=false};var database="papey_payment_flow_"+Guid.NewGuid().ToString("N");await using var admin=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(source.ConnectionString){Database="postgres"}.ConnectionString);await admin.OpenAsync();await new NpgsqlCommand($"CREATE DATABASE \"{database}\"",admin).ExecuteNonQueryAsync();source.Database=database;
var options=new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(source.ConnectionString).Options;var root=Path.Combine(Path.GetTempPath(),"papey-payment-tests-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);Process? server=null;
try{
 await using var db=new AppDbContext(options);await db.Database.MigrateAsync();
 Order Order(string number,string? authority=null)=>new(){OrderNumber=number,CustomerName="Test customer",CustomerPhone="09120000000",Province="Test",City="Test",FullAddress="Test",GrandTotal=100000,TotalAmount=100000,PaymentAuthority=authority};
 var untouched=Order("TEST-NO-AUTH");var cancel=Order("TEST-CANCEL","A"+new string('1',35));var paid=Order("TEST-PAID","A"+new string('2',35));paid.Status=OrderStatus.Shipped;paid.PaidAt=DateTime.UtcNow;paid.PaymentRefId="987654321";
 var digiCancel=Order("TEST-DIGIPAY-CANCEL");digiCancel.PaymentMethod=PaymentMethods.DigiPay;digiCancel.PaymentAuthority=DigiPayService.CheckoutAuthority("DGP-CANCEL");
 var digiAmount=Order("TEST-DIGIPAY-AMOUNT");digiAmount.PaymentMethod=PaymentMethods.DigiPay;digiAmount.PaymentAuthority=DigiPayService.CheckoutAuthority("DGP-AMOUNT");
 var digiPaid=Order("TEST-DIGIPAY-PAID");digiPaid.PaymentMethod=PaymentMethods.DigiPay;digiPaid.PaymentAuthority=DigiPayService.CheckoutAuthority("DGP-PAID");digiPaid.Status=OrderStatus.Shipped;digiPaid.PaidAt=DateTime.UtcNow;digiPaid.PaymentRefId="DGP-TRK-1";
 var digiPost=Order("TEST-DIGIPAY-POST");digiPost.PaymentMethod=PaymentMethods.DigiPay;digiPost.PaymentAuthority=DigiPayService.CheckoutAuthority("DGP-POST");
 var digiJson=Order("TEST-DIGIPAY-JSON");digiJson.PaymentMethod=PaymentMethods.DigiPay;digiJson.PaymentAuthority=DigiPayService.CheckoutAuthority("DGP-JSON");
 db.Orders.AddRange(untouched,cancel,paid,digiCancel,digiAmount,digiPaid,digiPost,digiJson);await db.SaveChangesAsync();
 var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();var port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
 var start=new ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};start.ArgumentList.Add(Path.GetFullPath("bin/Debug/net10.0/Papey.dll"));start.ArgumentList.Add("--urls");start.ArgumentList.Add($"http://127.0.0.1:{port}");
 foreach(var v in new Dictionary<string,string>{["ConnectionStrings__DefaultConnection"]=source.ConnectionString,["ASPNETCORE_ENVIRONMENT"]="Production",["Deployment__HttpsOnly"]="false",["Deployment__RequireSecureConfiguration"]="false",["DataProtection__KeyPath"]=root,["DataProtection__ApplicationName"]="PaymentFlowChecks",["ADMIN_USERNAME"]="test-owner",["ADMIN_PASSWORD"]="Disposable-test-owner-password-123",["ZARINPAL_MERCHANT_ID"]="00000000-0000-0000-0000-000000000000",["ZARINPAL_SANDBOX"]="true",["SMSIR_SANDBOX"]="true",["SMSIR_API_KEY"]="YOUR_DISABLED_TEST_KEY",["SMSIR_SANDBOX_API_KEY"]="YOUR_DISABLED_TEST_KEY",["ORDER_NOTIFICATION_PHONES"]=""})start.Environment[v.Key]=v.Value;
 server=Process.Start(start)!;var output=server.StandardOutput.ReadToEndAsync();var errors=server.StandardError.ReadToEndAsync();using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){BaseAddress=new Uri($"http://127.0.0.1:{port}")};for(var i=0;i<100;i++){try{if((await client.GetAsync("/healthz")).IsSuccessStatusCode)break;}catch{}if(server.HasExited)throw new Exception("Isolated server failed");await Task.Delay(200);}
 await client.GetAsync("/payment/callback?Status=NOK");await db.Entry(untouched).ReloadAsync();Check(untouched.Status==OrderStatus.Pending,"Missing callback authority cannot modify an unrelated unpaid order");
 await client.GetAsync("/payment/callback?Authority=malformed&Status=OK");await db.Entry(untouched).ReloadAsync();Check(untouched.Status==OrderStatus.Pending,"Malformed callback cannot trigger verification or change an order");
 var failed=await client.GetStringAsync("/payment/callback?Authority="+cancel.PaymentAuthority+"&Status=NOK");await db.Entry(cancel).ReloadAsync();Check(cancel.Status==OrderStatus.PaymentFailed&&cancel.PaidAt==null,"Cancelled payment stays unpaid");
 var success=await client.GetStringAsync("/payment/callback?Authority="+paid.PaymentAuthority+"&Status=NOK");await db.Entry(paid).ReloadAsync();Check(paid.Status==OrderStatus.Shipped&&paid.PaidAt!=null,"Repeated cancelled callback cannot downgrade an already paid shipment");Check(success.Contains("TEST-PAID")&&WebUtility.HtmlDecode(success).Contains("۹۸۷۶۵۴۳۲۱"),"Paid callback displays order and payment tracking reference after shipping");
 var adminDigiCallback=await client.GetAsync("/payment/digipay/callback?result=SUCCESS&providerId=PT-UNKNOWN&trackingCode=TRK&amount=1000&type=11&unexpected=ignored");
 var adminDigiLocation=adminDigiCallback.Headers.Location?.ToString()??"";
 Check((int)adminDigiCallback.StatusCode==302&&adminDigiLocation.StartsWith("/admin/payment-tests/return?")&&adminDigiLocation.Contains("providerId=PT-UNKNOWN")&&!adminDigiLocation.Contains("unexpected"),"Admin DigiPay callback stays on admin return and discards non-whitelisted fields");
 var digiCancelCallback=await client.GetAsync("/payment/digipay/callback?result=NOK&providerId=DGP-CANCEL&amount=1000000&trackingCode=TRK-CANCEL&type=11&unexpected=ignored");
 var digiCancelLocation=digiCancelCallback.Headers.Location?.ToString()??"";
 Check((int)digiCancelCallback.StatusCode==302&&digiCancelLocation.StartsWith("/payment/digipay/return?")&&digiCancelLocation.Contains("providerId=DGP-CANCEL")&&!digiCancelLocation.Contains("unexpected"),"Customer DigiPay callback routes to customer return with whitelisted fields only");
 var digiCancelPage=await client.GetAsync(digiCancelLocation);await db.Entry(digiCancel).ReloadAsync();
 Check(digiCancelPage.IsSuccessStatusCode&&digiCancel.Status==OrderStatus.PaymentFailed&&digiCancel.PaidAt==null,"Cancelled DigiPay payment stays unpaid and is marked failed");
 var digiAmountCallback=await client.GetAsync("/payment/digipay/callback?result=SUCCESS&providerId=DGP-AMOUNT&trackingCode=TRK-AMOUNT&amount=999&type=11");
 var digiAmountLocation=digiAmountCallback.Headers.Location?.ToString()??"";
 var digiAmountPage=await client.GetAsync(digiAmountLocation);await db.Entry(digiAmount).ReloadAsync();
 Check(digiAmountPage.IsSuccessStatusCode&&digiAmount.Status==OrderStatus.Pending&&digiAmount.PaidAt==null,"DigiPay amount mismatch cannot mark the order paid");
 var digiPaidCallback=await client.GetAsync("/payment/digipay/callback?result=NOK&providerId=DGP-PAID&trackingCode=TRK-PAID&amount=1000000&type=11");
 var digiPaidLocation=digiPaidCallback.Headers.Location?.ToString()??"";
 var digiPaidPage=await client.GetStringAsync(digiPaidLocation);await db.Entry(digiPaid).ReloadAsync();
 Check(digiPaid.Status==OrderStatus.Shipped&&digiPaid.PaidAt!=null&&digiPaid.PaymentRefId=="DGP-TRK-1"&&digiPaidPage.Contains("TEST-DIGIPAY-PAID"),"Repeated cancelled DigiPay callback cannot downgrade a paid shipment");
 var digiPostCallback=await client.PostAsync("/payment/digipay/callback",new FormUrlEncodedContent(new Dictionary<string,string>{{"result","NOK"},{"providerId","DGP-POST"},{"trackingCode","TRK-POST"},{"amount","1000000"},{"type","11"},{"unexpected","ignored"}}));
 var digiPostLocation=digiPostCallback.Headers.Location?.ToString()??"";
 Check((int)digiPostCallback.StatusCode==302&&digiPostLocation.StartsWith("/payment/digipay/return?")&&digiPostLocation.Contains("providerId=DGP-POST")&&!digiPostLocation.Contains("unexpected"),"Customer DigiPay form POST callback routes with whitelisted fields only");
 var digiPostPage=await client.GetAsync(digiPostLocation);await db.Entry(digiPost).ReloadAsync();
 Check(digiPostPage.IsSuccessStatusCode&&digiPost.Status==OrderStatus.PaymentFailed&&digiPost.PaidAt==null,"Customer DigiPay form POST cancellation stays unpaid");
 var digiJsonCallback=await client.PostAsync("/payment/digipay/callback",new StringContent("""{"result":"NOK","providerId":"DGP-JSON","trackingCode":"TRK-JSON","amount":1000000,"type":11,"unexpected":"ignored"}""",Encoding.UTF8,"application/json"));
 var digiJsonLocation=digiJsonCallback.Headers.Location?.ToString()??"";
 Check((int)digiJsonCallback.StatusCode==302&&digiJsonLocation.StartsWith("/payment/digipay/return?")&&digiJsonLocation.Contains("providerId=DGP-JSON")&&!digiJsonLocation.Contains("unexpected"),"Customer DigiPay JSON callback routes with whitelisted fields only");
 var digiJsonPage=await client.GetAsync(digiJsonLocation);await db.Entry(digiJson).ReloadAsync();
 Check(digiJsonPage.IsSuccessStatusCode&&digiJson.Status==OrderStatus.PaymentFailed&&digiJson.PaidAt==null,"Customer DigiPay JSON cancellation stays unpaid");
 Check(await db.OrderAdminSmsJobs.CountAsync()==0&&await db.OrderPrintJobs.CountAsync()==0,"Invalid, cancelled and repeated callbacks enqueue no paid-order side effects");
 var zarinpalPaid=Order("TEST-ZP-CANCEL","A"+new string('3',35));zarinpalPaid.PaymentMethod=PaymentMethods.Zarinpal;zarinpalPaid.Status=OrderStatus.Paid;zarinpalPaid.PaidAt=DateTime.UtcNow;zarinpalPaid.PaymentRefId="ZP-1";
 var zarinpalRejected=Order("TEST-ZP-REJECT","A"+new string('4',35));zarinpalRejected.PaymentMethod=PaymentMethods.Zarinpal;zarinpalRejected.Status=OrderStatus.Paid;zarinpalRejected.PaidAt=DateTime.UtcNow;zarinpalRejected.PaymentRefId="ZP-2";
 var digiUnrefunded=Order("TEST-DIGI-KEEP");digiUnrefunded.PaymentMethod=PaymentMethods.DigiPay;digiUnrefunded.PaymentAuthority=DigiPayService.CheckoutAuthority("DGP-KEEP");digiUnrefunded.Status=OrderStatus.Paid;digiUnrefunded.PaidAt=DateTime.UtcNow;
 var zarinpalTestPaid=Order("PT-CANCEL-TEST","test:"+"A"+new string('5',35));zarinpalTestPaid.PaymentMethod=PaymentMethods.Zarinpal;zarinpalTestPaid.Status=OrderStatus.Paid;zarinpalTestPaid.PaidAt=DateTime.UtcNow;zarinpalTestPaid.PaymentRefId="ZP-TEST";
 db.Orders.AddRange(zarinpalPaid,zarinpalRejected,digiUnrefunded,zarinpalTestPaid);await db.SaveChangesAsync();
 var reverseFake=new FakeZarinpalHttp{Json="""{"data":{"code":100,"message":"Reversed"},"errors":[]}"""};
 var cancellationZarinpal=new ZarinpalService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
  ["ZARINPAL_MERCHANT_ID"]="12dcf31b-48c6-427c-bb90-36440eeae702",["ZARINPAL_SANDBOX"]="false",["ZARINPAL_CALLBACK_URL"]="https://papey.ir/payment/callback"
 }).Build(),NullLogger<ZarinpalService>.Instance,new HttpClient(reverseFake));
 var canceller=new OrderCancellationService(new TestDbFactory(options),cancellationZarinpal);
 var cancelZarinpal=await canceller.CancelAsync(zarinpalPaid.Id);
 await db.Entry(zarinpalPaid).ReloadAsync();
 Check(cancelZarinpal.Success&&zarinpalPaid.Status==OrderStatus.Cancelled&&zarinpalPaid.PaidAt!=null&&reverseFake.Calls==1&&reverseFake.Url=="https://payment.zarinpal.com/pg/v4/payment/reverse.json","Admin cancellation reverses Zarinpal payment and cancels paid order");
 using(var reverseBody=JsonDocument.Parse(reverseFake.Body!)){Check(reverseBody.RootElement.GetProperty("authority").GetString()==zarinpalPaid.PaymentAuthority&&reverseBody.RootElement.GetProperty("merchant_id").GetString()=="12dcf31b-48c6-427c-bb90-36440eeae702","Admin cancellation sends stored Zarinpal authority and merchant");}
 var repeatCancel=await canceller.CancelAsync(zarinpalPaid.Id);
 Check(!repeatCancel.Success&&reverseFake.Calls==1,"Repeated cancellation does not call Zarinpal again");
 var digiCancelAttempt=await canceller.CancelAsync(digiUnrefunded.Id);
 await db.Entry(digiUnrefunded).ReloadAsync();
 Check(!digiCancelAttempt.Success&&digiUnrefunded.Status==OrderStatus.Paid&&reverseFake.Calls==1,"Admin cancellation refuses non-Zarinpal orders without provider call");
 reverseFake.Json="""{"data":{},"errors":{"code":-63,"message":"expired"}}""";
 var failedCancel=await canceller.CancelAsync(zarinpalRejected.Id);
 await db.Entry(zarinpalRejected).ReloadAsync();
 Check(!failedCancel.Success&&!failedCancel.Message.Contains("private")&&zarinpalRejected.Status==OrderStatus.Paid&&reverseFake.Calls==2,"Failed Zarinpal reversal leaves order paid");
 reverseFake.Json="""{"data":{"code":100,"message":"Reversed"},"errors":[]}""";
 var testCancel=await canceller.CancelAsync(zarinpalTestPaid.Id);
 await db.Entry(zarinpalTestPaid).ReloadAsync();
 Check(testCancel.Success&&zarinpalTestPaid.Status==OrderStatus.Cancelled&&reverseFake.Calls==3,"Paid Zarinpal payment-test order can be cancelled and refunded");
 using(var testBody=JsonDocument.Parse(reverseFake.Body!)){Check(testBody.RootElement.GetProperty("authority").GetString()==zarinpalTestPaid.PaymentAuthority!["test:".Length..],"Payment-test cancellation strips internal test prefix from authority");}
 Console.WriteLine($"{checks} HTTP payment flow checks passed; no provider or financial calls.");
}finally{if(server is {HasExited:false}){server.Kill(true);await server.WaitForExitAsync();}await new NpgsqlCommand($"DROP DATABASE \"{database}\" WITH (FORCE)",admin).ExecuteNonQueryAsync();if(Path.GetDirectoryName(root)==Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar)&&Path.GetFileName(root).StartsWith("papey-payment-tests-"))Directory.Delete(root,true);}
sealed class TestDbFactory(DbContextOptions<AppDbContext> options):IDbContextFactory<AppDbContext>
{
 public AppDbContext CreateDbContext()=>new(options);
 public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct=default)=>Task.FromResult(CreateDbContext());
}
sealed class FakeZarinpalHttp:HttpMessageHandler
{
 public int Calls;public string? Url,Body;public string Json="{}";
 protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
 {Calls++;Url=request.RequestUri!.ToString();Body=await request.Content!.ReadAsStringAsync(ct);return new(HttpStatusCode.OK){Content=new StringContent(Json,Encoding.UTF8,"application/json")};}
}
