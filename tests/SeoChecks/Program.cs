using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Papey.Data;
using Papey.Models;
using Papey.Services;

void Check(bool ok, string text) { if (!ok) throw new Exception(text); Console.WriteLine("PASS: " + text); }
var product = new Product { Id = 42, Name = "A </script> test", Price = 250000, IsActive = true, HasUnlimitedStock = false, Category = new Category { Name = "دسته تست" } };
product.Variants.Add(new() { Product = product, IsEnabled = true, Stock = 2 });
using (var json = JsonDocument.Parse(StoreSeo.ProductJson(product, "https://papey.ir/product/test", "https://papey.ir/test.jpg")))
{
    var root = json.RootElement;
    var offer = root.GetProperty("offers");
    Check(offer.GetProperty("priceCurrency").GetString() == "IRR" && offer.GetProperty("price").GetDecimal() == 2500000m, "Schema converts toman to rial without changing storefront prices");
    Check(offer.GetProperty("availability").GetString()!.EndsWith("InStock"), "Enabled stock is available");
    Check(offer.GetProperty("seller").GetProperty("@type").GetString() == "Organization" && offer.GetProperty("seller").GetProperty("url").GetString() == "https://papey.ir/", "Product offer identifies the store as seller");
    Check(root.GetProperty("category").GetString() == "دسته تست", "Product schema includes its real category");
    Check(!StoreSeo.ProductJson(product, "url", null).Contains("</script>"), "JSON-LD safely escapes markup in product names");
}
product.Variants[0].Stock = 0;
Check(StoreSeo.ProductJson(product, "url", null).Contains("OutOfStock"), "Zero limited stock is unavailable");
product.HasUnlimitedStock = true;
Check(StoreSeo.ProductJson(product, "url", null).Contains("InStock"), "Unlimited enabled variants remain available");
product.Variants.Add(new() { Product = product, IsEnabled = true, PriceOverride = 300000 });
using (var json = JsonDocument.Parse(StoreSeo.ProductJson(product, "url", null)))
    Check(json.RootElement.GetProperty("offers").GetProperty("highPrice").GetDecimal() == 3000000m, "Variant prices produce an accurate offer range");
Check(StoreSeo.Description(new string('x', 200), "fallback").Length <= 160, "Descriptions are bounded");

var source = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PAPEY_TEST_CONNECTION") ?? throw new Exception("Explicit test connection required")) { Pooling = false };
var database = "papey_seo_checks_" + Guid.NewGuid().ToString("N");
await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(source.ConnectionString) { Database = "postgres" }.ConnectionString);
await admin.OpenAsync();
await new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin).ExecuteNonQueryAsync();
source.Database = database;
var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(source.ConnectionString).Options;
try
{
    await using var db = new AppDbContext(options);
    await db.Database.MigrateAsync();
    var category = new Category { Name = "Test category", Slug = "test-category", IsActive = true };
    var empty = new Category { Name = "Empty", Slug = "empty-category", IsActive = true };
    var item = new Product { Name = "Test product", Slug = "test-product", Price = 123000, Category = category, ImageUrl = "/uploads/test.jpg" };
    item.Variants.Add(new() { Color = "Black", Size = "M", Stock = 1 });
    db.Categories.Add(empty);
    db.Products.Add(item);
    db.Products.Add(new() { Name = "Hidden", Slug = "hidden", Category = category, IsActive = false });
    await db.SaveChangesAsync();
    var futureType=new ProductTypeEntity {Name="کاپشن",IsActive=true};db.ProductTypes.Add(futureType);await db.SaveChangesAsync();
    var seo = new StoreSeo(new Factory(options), new ConfigurationBuilder().Build());
    Check(ClothingSearchTerms.PrintedName("کاپشن")=="کاپشن چاپی"&&ClothingSearchTerms.PrintedName("پلیور")=="پلیور چاپی","Future clothing names gain printed-clothing search terms without code changes");
    Check(ClothingSearchTerms.PrintedName("بیسیک")=="بیسیک"&&ClothingSearchTerms.PrintedName("هودی ساده")=="هودی ساده"&&ClothingSearchTerms.PrintedName("هودی چاپی")=="هودی چاپی","Plain garments and existing printed labels are not mislabelled or duplicated");
    var futureUrl="https://papey.ir/products?type="+futureType.Id;
    Check(!(await seo.ReadAsync(futureUrl)).Indexable&&!(await seo.SitemapAsync()).Contains(futureUrl),"Empty future clothing type stays out of the sitemap and indexing");
    item.ProductTypeId=futureType.Id;await db.SaveChangesAsync();
    var futurePage=await seo.ReadAsync(futureUrl);
    Check(futurePage.Indexable&&futurePage.Title!.Contains("کاپشن چاپی")&&futurePage.Description.Contains("کاپشن چاپی")&&(await seo.SitemapAsync()).Contains(futureUrl),"Adding an active jacket automatically enables its SEO title, description and sitemap URL");
    futureType.IsActive=false;await db.SaveChangesAsync();
    Check(!(await seo.ReadAsync(futureUrl)).Indexable&&!(await seo.SitemapAsync()).Contains(futureUrl),"Deactivated clothing types leave the sitemap and indexing");
    futureType.IsActive=true;await db.SaveChangesAsync();
    var page = await seo.ReadAsync("https://untrusted-host.example/product/test-product?utm_source=test");
    Check(page.Indexable && page.Canonical == "https://papey.ir/product/test-product" && page.Image == "https://papey.ir/uploads/test.jpg", "Canonical and preview URLs use the configured site, stripping campaign parameters");
    Check(page.Title!.Contains("Test product") && page.ProductJson is not null, "Product-specific title and structured data are generated");
    Check(!(await seo.ReadAsync("https://papey.ir/product/hidden")).Indexable && !(await seo.ReadAsync("https://papey.ir/account/orders")).Indexable, "Hidden products and account pages are not indexable");
    var homePage = await seo.ReadAsync("https://papey.ir/");
    Check(homePage.Title!.Contains("تیشرت چاپی"), "Homepage targets printed T-shirts naturally");
    using (var homeSchema = JsonDocument.Parse(homePage.SiteJson!))
    {
        var graph = homeSchema.RootElement.GetProperty("@graph").EnumerateArray().ToArray();
        var store = graph.First(item => item.GetProperty("@type").GetString() == "OnlineStore");
        Check(store.GetProperty("logo").GetString() == "https://papey.ir/img/papey-touch-icon.png" && store.GetProperty("telephone").GetString() == "+989122197962" && store.GetProperty("sameAs").GetArrayLength() >= 2 && store.TryGetProperty("contactPoint", out _), "Homepage structured data includes store identity and contact links");
        var website = graph.First(item => item.GetProperty("@type").GetString() == "WebSite");
        Check(website.GetProperty("potentialAction").GetProperty("@type").GetString() == "SearchAction" && website.GetProperty("potentialAction").GetProperty("target").GetProperty("urlTemplate").GetString() == "https://papey.ir/search?q={search_term_string}", "Homepage structured data exposes site search");
    }
    Check((await seo.ReadAsync("https://papey.ir/custom-design")).Title!.Contains("سفارش تیشرت کاستوم"), "Custom order page has its own search intent");
    Check((await seo.ReadAsync("https://papey.ir/guides/tshirt-print-design")).Indexable, "Design guide is indexable");
    Check((await seo.ReadAsync("https://papey.ir/guides/dtf-printing")).Title!.Contains("چاپ DTF"),"DTF method guide has indexable intent-specific metadata");
    Check((await seo.ReadAsync("https://papey.ir/printed-tshirts")).Title!.Contains("تیشرت چاپی"), "T-shirt landing page targets its own shopping intent");
    Check((await seo.ReadAsync("https://papey.ir/printed-hoodies")).Title!.Contains("خرید هودی چاپی"),"Hoodie landing page targets its own shopping intent");
    var rulesPage = await seo.ReadAsync("https://papey.ir/rules");
    Check(rulesPage.Indexable && rulesPage.Canonical == "https://papey.ir/rules" && rulesPage.Title!.Contains("قوانین") && rulesPage.SiteJson is not null, "Rules page is indexable with metadata and breadcrumb structured data");
    var robotsText = seo.RobotsText();
    Check(robotsText.Contains("User-agent: OAI-SearchBot") && robotsText.Contains("User-agent: ChatGPT-User") && robotsText.Contains("Disallow: /api/") && robotsText.Contains("Disallow: /hubs/") && robotsText.Contains("Disallow: /not-found") && robotsText.Contains("Sitemap: https://papey.ir/sitemap.xml"), "robots.txt explicitly allows OpenAI search crawlers and protects private routes");
    var llmsText = await seo.LlmsTextAsync();
    Check(llmsText.Contains("# پاپی") && llmsText.Contains("https://papey.ir/products") && llmsText.Contains("https://papey.ir/rules") && llmsText.Contains("https://papey.ir/sitemap.xml") && llmsText.Contains(futureUrl) && llmsText.Contains("کاپشن چاپی"), "llms.txt exposes store pages, active clothing types and the sitemap");
    Check(!(await seo.ReadAsync("https://papey.ir/products?type=99999")).Indexable, "Invalid clothing types are not indexable");
    Check(!(await seo.ReadAsync("https://papey.ir/category/empty-category")).Indexable, "Empty categories are not indexable");
    Check(!(await seo.ReadAsync("https://papey.ir/products?sort=price")).Indexable, "Faceted sort pages cannot create duplicate indexed catalogs");
    using(var breadcrumbs=JsonDocument.Parse(page.SiteJson!)) Check(breadcrumbs.RootElement.GetProperty("@type").GetString()=="BreadcrumbList"&&breadcrumbs.RootElement.GetProperty("itemListElement")[1].GetProperty("@type").GetString()=="ListItem", "Breadcrumb JSON-LD uses valid schema types and canonical URLs");
    var sitemap = XDocument.Parse(await seo.SitemapAsync());
    XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
    var urls = sitemap.Descendants(ns + "loc").Select(x => x.Value).ToArray();
    Check(urls.Contains("https://papey.ir/product/test-product") && urls.Contains("https://papey.ir/category/test-category"), "Sitemap includes active products and their categories");
    Check(urls.Contains("https://papey.ir/guides/dtf-printing")&&urls.Contains("https://papey.ir/printed-hoodies")&&urls.Contains("https://papey.ir/printed-tshirts")&&urls.Contains("https://papey.ir/guides/tshirt-print-design")&&urls.Contains("https://papey.ir/rules"),"Search landing pages, guides and rules appear in the sitemap");
    XNamespace imageNs="http://www.google.com/schemas/sitemap-image/1.1";
    Check(sitemap.Descendants(imageNs+"loc").Any(x=>x.Value=="https://papey.ir/uploads/test.jpg"),"Image sitemap includes the real active product photo");
    Check(!urls.Any(u => u.Contains("hidden") || u.Contains("empty-category") || u.Contains("/account")), "Sitemap excludes inactive products, empty categories and private pages");
    var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();var port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
    var start=new ProcessStartInfo("dotnet") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};start.ArgumentList.Add(Path.GetFullPath("bin/Debug/net10.0/Papey.dll"));start.ArgumentList.Add("--urls");start.ArgumentList.Add($"http://127.0.0.1:{port}");
    var keyPath=Path.Combine(Path.GetTempPath(),"papey-seo-keys-"+Guid.NewGuid().ToString("N"));
    foreach(var pair in new Dictionary<string,string>{["ConnectionStrings__DefaultConnection"]=source.ConnectionString,["Deployment__HttpsOnly"]="false",["Deployment__RequireSecureConfiguration"]="false",["ASPNETCORE_ENVIRONMENT"]="Production",["DataProtection__KeyPath"]=keyPath,["DataProtection__ApplicationName"]="SeoChecks",["ADMIN_USERNAME"]="seo-test-owner",["ADMIN_PASSWORD"]="DisposableSeoOwner2026!",["SMSIR_SANDBOX"]="true",["SMSIR_SANDBOX_API_KEY"]="YOUR_DISABLED_TEST_KEY",["SMSIR_API_KEY"]="YOUR_DISABLED_TEST_KEY",["ZARINPAL_MERCHANT_ID"]="",["ZARINPAL_SANDBOX"]="true"})start.Environment[pair.Key]=pair.Value;
    using var server=Process.Start(start)!;var output=server.StandardOutput.ReadToEndAsync();var errors=server.StandardError.ReadToEndAsync();
    try {
        using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){BaseAddress=new Uri($"http://127.0.0.1:{port}")};
        for(var i=0;i<100;i++){try{if((await client.GetAsync("/healthz")).IsSuccessStatusCode)break;}catch{}if(server.HasExited)throw new Exception("SEO test server failed");await Task.Delay(150);}
        foreach(var path in new[]{"/product/missing-product","/category/missing-category"}){var response=await client.GetAsync(path);Check(response.StatusCode==HttpStatusCode.NotFound,"Missing catalog URL returns HTTP 404: "+path+" ("+(int)response.StatusCode+")");}
        var invalid=await client.GetStringAsync("/products?type=999999");Check(invalid.Contains("noindex,follow"),"Invalid filter is noindex in server-rendered HTML");
        foreach(var path in new[]{"/","/printed-tshirts","/printed-hoodies","/guides/dtf-printing","/guides/tshirt-print-design","/custom-design","/product/test-product","/rules"}){
            var response=await client.GetAsync(path);var body=await response.Content.ReadAsStringAsync();Check(response.IsSuccessStatusCode&&body.Contains("rel=\"canonical\"")&&body.Contains("name=\"description\""),"Public page has server-rendered SEO metadata: "+path);
            Check(Regex.Matches(body,"<title>").Count==1,"One title element for "+path);
            Check(Regex.Matches(body,"<h1(?:\\s|>)",RegexOptions.IgnoreCase).Count==1,"Exactly one H1 for "+path);
            Check(!body.Contains("application/ld&#x2B;json")&&!body.Contains("application/ld&#43;json"),"Raw JSON-LD script type for "+path);
            var ldTags=Regex.Matches(body,"<script type=\"application/ld\\+json\">(?<json>.*?)</script>",RegexOptions.Singleline);
            Check(ldTags.Count>=1,"Server-rendered JSON-LD exists for "+path);
            foreach(Match tag in ldTags) using(var parsed=JsonDocument.Parse(tag.Groups["json"].Value)){ }
            if(path=="/"){
                var decoded=WebUtility.HtmlDecode(body);
                Check(decoded.Contains("راهنمای خرید تیشرت چاپی، هودی چاپی و لباس کاستوم"),"Homepage H1 contains the target shopping phrase");
                Check(!body.Contains("cdn.jsdelivr.net")&&body.Contains("/fonts/Vazirmatn-Variable.woff2"),"Homepage uses the self-hosted font without a third-party CDN");
            }
            if(path=="/printed-tshirts") Check(WebUtility.HtmlDecode(body).Contains("مدل‌های تیشرت چاپی"),"T-shirt landing page renders its catalog heading");
            if(path=="/printed-hoodies") Check(WebUtility.HtmlDecode(body).Contains("مدل‌های هودی چاپی"),"Hoodie landing page renders its catalog heading");
            if(path=="/rules") Check(body.Contains("name=\"robots\" content=\"index,follow,max-image-preview:large\""),"Rules page is indexable in server-rendered HTML");
        }
        var typeResponse=await client.GetAsync($"/products?type={futureType.Id}");
        var typeBody=await typeResponse.Content.ReadAsStringAsync();
        var typeDecoded=WebUtility.HtmlDecode(typeBody);
        Check(typeResponse.IsSuccessStatusCode&&Regex.Matches(typeBody,"<h1(?:\\s|>)",RegexOptions.IgnoreCase).Count==1&&typeDecoded.Contains("کاپشن چاپی")&&typeDecoded.Contains("Test product"),"Active type catalog renders one keyword-specific H1 and its products");
        var robotsResponse=await client.GetAsync("/robots.txt");
        var robotsBody=await robotsResponse.Content.ReadAsStringAsync();
        Check(robotsResponse.IsSuccessStatusCode&&robotsBody.Contains("User-agent: OAI-SearchBot")&&robotsBody.Contains("User-agent: ChatGPT-User")&&robotsBody.Contains("Disallow: /api/")&&robotsBody.Contains("Sitemap: https://papey.ir/sitemap.xml"),"robots.txt serves explicit OpenAI search crawler rules");
        var llmsResponse=await client.GetAsync("/llms.txt");
        var llmsBody=await llmsResponse.Content.ReadAsStringAsync();
        Check(llmsResponse.IsSuccessStatusCode&&llmsResponse.Content.Headers.ContentType?.MediaType=="text/plain"&&llmsBody.Contains("# پاپی")&&llmsBody.Contains("https://papey.ir/sitemap.xml"),"llms.txt serves a plain-text store guide");
        var headRobots=await client.SendAsync(new HttpRequestMessage(HttpMethod.Head,"/robots.txt"));
        Check(headRobots.StatusCode==HttpStatusCode.OK,"HEAD robots.txt succeeds");
        var fontResponse=await client.GetAsync("/fonts/Vazirmatn-Variable.woff2");
        var fontBytes=await fontResponse.Content.ReadAsByteArrayAsync();
        Check(fontResponse.IsSuccessStatusCode&&fontBytes.Length>100000&&fontBytes[0]=='w'&&fontBytes[1]=='O'&&fontBytes[2]=='F'&&fontBytes[3]=='2',"Self-hosted Vazirmatn variable font is served locally");
        const string indexNowKey="f3c9a7d2e4b14c8fa6d10e2b7c9f4a53";
        var indexNowPath=Path.Combine(Directory.GetCurrentDirectory(),"wwwroot",indexNowKey+".txt");
        Check(File.Exists(indexNowPath)&&File.ReadAllText(indexNowPath).Trim()==indexNowKey,"IndexNow key file exists and matches its filename");
        var keyResponse=await client.GetAsync($"/{indexNowKey}.txt");
        var keyBody=await keyResponse.Content.ReadAsStringAsync();
        Check(keyResponse.IsSuccessStatusCode&&keyBody.Trim()==indexNowKey,"IndexNow key file is publicly served");
        var contact=await client.GetAsync("/contact");Check(contact.StatusCode==HttpStatusCode.MovedPermanently&&contact.Headers.Location?.OriginalString=="/about#contact","Old contact URL permanently redirects to combined page");
        var slash=await client.GetAsync("/products/");Check(slash.StatusCode==HttpStatusCode.MovedPermanently,"Trailing-slash catalog duplicate redirects permanently");
    } finally {if(!server.HasExited){server.Kill(true);await server.WaitForExitAsync();}if(Directory.Exists(keyPath)&&Path.GetFileName(keyPath).StartsWith("papey-seo-keys-"))Directory.Delete(keyPath,true);}
    item.IsActive = false; await db.SaveChangesAsync();
    Check(!(await seo.SitemapAsync()).Contains("test-product"), "Sitemap updates after product visibility changes");
}
finally { await new NpgsqlCommand($"DROP DATABASE \"{database}\" WITH (FORCE)", admin).ExecuteNonQueryAsync(); }

sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext() => new(options);
}
