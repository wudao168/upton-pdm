using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class GageStudyTests
{
    private static JsonObject MotionStudy(Guid id)
    {
        static object Part(string kind) => new
        {
            kind, brand = "试验品牌", series = "", model = "M1", source = "自定义",
            @params = new Dictionary<string, double> { ["rpm"] = 3000, ["mass"] = 1.5,
                [kind switch { "gear" => "ratio", "motor" => "rated", _ => "lead" }] = 5 }
        };
        static object Axis(string kind, bool geared) => new
        {
            kind, stroke = 200, speed = 100, accel = 1.0, decel = 1.2, mass = 2.5, friction = .01, external = 0,
            armX = -10, armY = 15, armZ = 0, precision = .02, radial = 5, axial = 12,
            motor = Part("motor"), gear = geared ? Part("gear") : null, actuator = Part(kind),
            lockMotor = true, lockGear = false, lockActuator = true
        };
        return JsonSerializer.SerializeToNode(new
        {
            id, revision = 1, date = "2026-12-18", projectId = "", project = "", projectName = "", customer = "",
            item = "三轴搬运", product = "工件", tester = "", company = "",
            mode = "双列 XYZ", drive = "双伺服同步", method = "自动选型", profile = "S 曲线", notes = "",
            angle = 90, payload = 12, tool = 5, span = 250, offset = -10, safety = 1.5,
            maxInertia = 5, life = 20000, target = 10, share = 60, syncRpm = 0, syncTorque = 0,
            axes = new { X = Axis("belt", true), Y = Axis("screw", false), Z = Axis("screw", true) },
            steps = new[]
            {
                new { name = "取件", loaded = false, wait = 1, target = new { X = 0, Y = 0, Z = 80 } },
                new { name = "搬运", loaded = true, wait = 0, target = new { X = 150, Y = 30, Z = 0 } }
            }
        })!.AsObject();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task MotionUsesDesignToolsGrantAndPersonalScopedSnapshots(bool withBrands, bool withSupports)
    {
        var id = Guid.NewGuid();
        var study = MotionStudy(id);
        if (withBrands)
            study["autoBrands"] = new JsonObject { ["motor"] = "品牌甲", ["gear"] = "", ["actuator"] = "品牌乙" };
        if (withSupports)
        {
            var y = study["axes"]!["Y"]!["actuator"]!["params"]!;
            y["shaft"] = 20;
            y["rootDiameter"] = 16.5;
            y["supportSpan"] = 650;
            y["supportType"] = 1;
            var z = study["axes"]!["Z"]!["actuator"]!["params"]!;
            z["rootDiameter"] = 12;
            z["supportSpan"] = 480;
            z["compressionSpan"] = 360;
            z["supportType"] = 4;
        }
        JsonObject Variant(Action<JsonObject> edit)
        {
            var copy = study.DeepClone().AsObject();
            edit(copy);
            return copy;
        }
        return AssertPersonalSnapshotAsync(DesignToolsPermissions.MotionRoute, "MS-", id, study, "item", "三轴搬运",
            Variant(p => p["projectId"] = Guid.NewGuid()), Variant(p => p["axes"]!["X"]!["motor"]!["model"] = "M2"),
            Variant(p => p["revision"] = 2), Variant(p => p["id"] = Guid.NewGuid()), Variant(p => p["mode"] = "无"),
            Variant(p => p["axes"]!["X"]!["actuator"]!["params"]!["supportSpan"] = 120),
            Variant(p => p["axes"]!["Y"]!["actuator"]!["params"]!["supportType"] = 2.5),
            Variant(p => p["autoBrands"] = null),
            Variant(p => p["autoBrands"] = new JsonObject { ["motor"] = "", ["gear"] = "" }),
            Variant(p => p["axes"]!["Z"]!["mass"] = -5), Variant(p => p["steps"]![0]!["target"]!["X"] = "0"),
            Variant(p => p["steps"] = new JsonArray()), Variant(p => p["share"] = 101), Variant(p => p["result"] = "合格"));
    }

    [Theory]
    [InlineData("supportSpan")]
    [InlineData("compressionSpan")]
    [InlineData("rootDiameter")]
    [InlineData("supportType")]
    public void MotionScrewGeometryIsOptionalAndLimitedToScrews(string key)
    {
        var id = Guid.NewGuid();
        var study = MotionStudy(id);
        var screw = study["axes"]!["Y"]!["actuator"]!["params"]!.AsObject();
        void Validate() => MotionInput.Validate(JsonSerializer.SerializeToElement(study), id);
        Validate();
        foreach (var n in key == "supportType" ? new[] { 1d, 2, 3, 4 } : new[] { .01, 3.75, 1e6 })
        {
            screw[key] = n;
            Validate();
        }
        foreach (var n in key == "supportType" ? new[] { -1d, 0, 1.1, 5 } : new[] { -1d, 0, .0099, 1e6 + .01 })
        {
            screw[key] = n;
            Assert.Throws<PdmRuleException>(Validate);
        }
        screw[key] = "1";
        Assert.Throws<PdmRuleException>(Validate);
        screw[key] = null;
        Assert.Throws<PdmRuleException>(Validate);
        screw.Remove(key);
        foreach (var part in new[] { "actuator", "motor", "gear" })
        {
            var parameters = study["axes"]!["X"]![part]!["params"]!.AsObject();
            parameters[key] = 1;
            Assert.Throws<PdmRuleException>(Validate);
            parameters.Remove(key);
        }
        Validate();
    }

    [Fact]
    public void MotionScrewRootDiameterUsesNominalDiameterWhenAvailableAndNeverInputShaftSize()
    {
        var id = Guid.NewGuid();
        var study = MotionStudy(id);
        var screw = study["axes"]!["Y"]!["actuator"]!["params"]!.AsObject();
        void Validate() => MotionInput.Validate(JsonSerializer.SerializeToElement(study), id);
        screw["inShaft"] = 8;
        screw["rootDiameter"] = 12;
        Validate();
        screw["shaft"] = 12;
        Validate();
        screw["shaft"] = 11.999;
        Assert.Throws<PdmRuleException>(Validate);
        screw.Remove("rootDiameter");
        Validate();
        screw["rootDiameter"] = 12;
        Assert.Throws<PdmRuleException>(Validate);
    }

    [Fact]
    public void MotionBrandPreferencesHaveThreeIndependentOptionalValues()
    {
        var id = Guid.NewGuid();
        var plan = MotionStudy(id);
        var brands = new JsonObject { ["motor"] = "", ["gear"] = "", ["actuator"] = "" };
        plan["autoBrands"] = brands;
        void Validate() => MotionInput.Validate(JsonSerializer.SerializeToElement(plan), id);
        Validate();
        foreach (var key in new[] { "motor", "gear", "actuator" })
        {
            brands[key] = new string('牌', 100);
            Validate();
            brands[key] = new string('牌', 101);
            Assert.Throws<PdmRuleException>(Validate);
            brands[key] = 1;
            Assert.Throws<PdmRuleException>(Validate);
            brands[key] = null;
            Assert.Throws<PdmRuleException>(Validate);
            brands.Remove(key);
            Assert.Throws<PdmRuleException>(Validate);
            brands[key] = "";
        }
        brands["other"] = "";
        Assert.Throws<PdmRuleException>(Validate);
        plan["autoBrands"] = new JsonArray();
        Assert.Throws<PdmRuleException>(Validate);
    }

    [Fact]
    public void MotionChecksEntireSnapshotIncludingStepAndComponentLimits()
    {
        var id = Guid.NewGuid();
        var study = MotionStudy(id);
        var steps = study["steps"]!.AsArray();
        while (steps.Count < 60) steps.Add(steps[0]!.DeepClone());
        MotionInput.Validate(JsonSerializer.SerializeToElement(study), id);
        void Invalid(Action<JsonObject> edit)
        {
            var copy = study.DeepClone().AsObject();
            edit(copy);
            Assert.Throws<PdmRuleException>(() => MotionInput.Validate(JsonSerializer.SerializeToElement(copy), id));
        }
        Invalid(p => p["steps"]!.AsArray().Add(steps[0]!.DeepClone()));
        Invalid(p => p["steps"]![59]!["loaded"] = 1);
        Invalid(p => p["steps"]![59]!["name"] = " ");
        Invalid(p => p["axes"]!["Y"]!["motor"]!["params"]!["overflow"] = 1);
        Invalid(p => p["axes"]!["Z"]!["motor"]!["params"]!["rpm"] = "快");
        Invalid(p => p["axes"]!["Z"]!["motor"]!["params"]!["rpm"] = 0);
        Invalid(p => p["axes"]!["X"]!["actuator"]!["params"]!["efficiency"] = 1.1);
        Invalid(p => p["axes"]!["X"]!["actuator"]!["params"]!["无效"] = 5);
        Invalid(p => p["axes"]!["Y"]!["motor"]!["params"]!["mass"] = -1);
        Invalid(p => p["axes"]!["X"]!["gear"]!["brand"] = "");
        Invalid(p => p["axes"]!["Y"]!["motor"]!["kind"] = "gear");
        Invalid(p => p["axes"]!["X"]!["stroke"] = 0);
        Invalid(p => p["axes"]!["Z"]!["extra"] = 1);
        Invalid(p => p["axes"]!["Z"]!["external"] = -.1);
        Invalid(p => p["axes"]!["Z"]!["actuator"]!["params"]!.AsObject().Remove("lead"));
        Invalid(p => p["axes"]!["X"]!["gear"]!["params"]!.AsObject().Remove("ratio"));
        Invalid(p => p["drive"] = "单列驱动");
        Invalid(p => p["steps"]![0]!["target"]!["Y"] = 200.000001);
        Invalid(p => p["steps"]![0]!["wait"] = 86400);
        Invalid(p => p["syncTorque"] = -1);
        Invalid(p => p["share"] = 49);
        Invalid(p => p["maxInertia"] = 0);
        Invalid(p => p["target"] = 1e13);
        Invalid(p => p.Remove("projectId"));
        Invalid(p => p["date"] = "2026-02-31");
    }

    [Fact]
    public void MotionMovementUsesActiveAxesAbsoluteCoordinatesAndTransmission()
    {
        var plan = MotionStudy(Guid.NewGuid());
        var id = plan["id"]!.GetValue<Guid>();
        plan["mode"] = "水平单轴";
        plan["drive"] = "单列驱动";
        plan["axes"]!["Z"]!["actuator"]!["params"]!.AsObject().Remove("lead");
        plan["axes"]!["X"]!["stroke"] = .000001;
        plan["axes"]!["X"]!["actuator"]!["params"] = new JsonObject { ["pitch"] = 5, ["teeth"] = 24 };
        plan["steps"]![0]!["wait"] = 0;
        plan["steps"]![1]!["target"]!["X"] = .000001;
        plan["steps"]![1]!["target"]!["Y"] = 300;
        void Validate() => MotionInput.Validate(JsonSerializer.SerializeToElement(plan), id);
        Validate();
        plan["steps"]![1]!["target"]!["X"] = 0;
        Assert.Throws<PdmRuleException>(Validate);
        plan["mode"] = "垂直单轴";
        plan["axes"]!["Z"]!["actuator"]!["params"]!["lead"] = 10;
        plan["steps"]!.AsArray().RemoveAt(1);
        plan["steps"]![0]!["target"]!["Z"] = 200;
        Assert.Throws<PdmRuleException>(Validate);
        plan["steps"]![0]!["target"]!["Z"] = 0;
        Validate();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("分别接箱")]
    [InlineData("共用主抽阀")]
    public Task HeliumUsesDesignToolsGrantAndPersonalScopedSnapshots(string? connection)
    {
        var id = Guid.NewGuid();
        var study = new {
            id, revision = 1, date = "2026-12-17", projectId = "", project = "", projectName = "", customer = "",
            item = "单箱模拟", product = "壳体", shape = "矩形", length = "500", width = "400", height = "300",
            occupied = "20", quantity = "1", partVolume = "5", startPressure = "1013.25", targetPressure = "0.1",
            sv = "SV 300 B", svSpeed = "240", wau = "WAU 1001", wauSpeed = "1000", groups = "1", gasLoad = "0.01",
            detector = "INFICON LDS3000", mode = "ULTRA 1000 Hz", heSpeed = "5", maxInlet = "0.2", minLeak = "5e-12",
            backing = "D16C", backingSpeed = "17.01", holding = "无", connection = "箱侧并抽",
            mainDiameter = "100", testDiameter = "40", foreDiameter = "25", mainLength = "1", testLength = "0.5",
            foreLength = "1", partTarget = "10", fillPressure = "3", concentration = "100", recovery = "80", measureTime = "30",
            limit = "5e-6", leak = "1e-6", background = "1e-9", noise = "1e-10", curve = "0.1,730\n1,780"
        };
        if (connection is not null)
        {
            var plan = JsonSerializer.SerializeToNode(study)!.AsObject();
            foreach (var field in new[] { "groups", "sv", "wau", "svSpeed", "wauSpeed", "curve" })
                plan.Remove(field);
            var shared = connection == "共用主抽阀";
            plan["revision"] = 2;
            plan["mainConnection"] = connection;
            plan["mainPipe"] = "ISO100";
            plan["mainBends"] = "2";
            plan["mainExtra"] = "0";
            if (!shared) plan["mainDiameter"] = "";
            var group = new
            {
                sv = "SV 220 B", wau = "WAU 501", svName = "", wauName = "",
                svSpeed = "180", svUltimate = "0.08", wauSpeed = "505", maxDelta = "80", curve = study.curve,
                mainPipe = "ISO63", mainDiameter = "63", mainLength = "1", mainBends = "2", mainExtra = "0"
            };
            var second = group with
            {
                sv = "SV 300 B", svSpeed = "240", wau = "无", wauSpeed = "", maxDelta = "",
                mainLength = "0", mainBends = "0", curve = "0.1,123\n5,240"
            };
            var pumps = new[] { group, second };
            plan["pumpGroups"] = JsonSerializer.SerializeToNode(pumps);
            JsonObject Variant(string key, object value)
            {
                var copy = plan.DeepClone().AsObject();
                copy[key] = JsonSerializer.SerializeToNode(value);
                return copy;
            }
            var maxGroups = Variant("pumpGroups", Enumerable.Repeat(group, 100));
            HeliumInput.Validate(JsonSerializer.SerializeToElement(maxGroups), id);
            return AssertPersonalSnapshotAsync(DesignToolsPermissions.HeliumRoute, "HE-", id, plan,
                "mainConnection", connection, Variant("projectId", Guid.NewGuid()), Variant("pumpGroups", pumps.Reverse()),
                Variant("pumpGroups", Array.Empty<object>()), Variant("pumpGroups", Enumerable.Repeat(group, 101)),
                Variant("pumpGroups", new object[] { group, "无" }), Variant("pumpGroups", new[] { group, second with { mainLength = "-1" } }),
                Variant("pumpGroups", new[] { group, second with { curve = "1,12;1,50" } }),
                Variant("pumpGroups", new[] { group with { maxDelta = "" } }),
                Variant("pumpGroups", new[] { group with { svUltimate = "NaN" } }),
                Variant("mainConnection", "其他"), Variant("groups", "1"), Variant("sv", "SV 300 B"),
                shared ? Variant("mainBends", "1.5") : Variant("mainConnection", "共用主抽阀"));
        }
        return AssertPersonalSnapshotAsync(DesignToolsPermissions.HeliumRoute, "HE-", id, study, "curve", study.curve,
            study with { projectId = Guid.NewGuid().ToString() }, study with { connection = "前级保压" },
            study with { occupied = "60" }, study with { concentration = "101" }, study with { id = Guid.NewGuid() },
            study with { curve = "1,230;1,314" }, study with { partTarget = "1100" },
            study with { measureTime = "NaN" }, study with { revision = 2 }, study with { item = " " });
    }

    [Fact]
    public Task PressFitUsesDesignToolsGrantAndPersonalScopedSnapshots()
    {
        var id = Guid.NewGuid();
        var study = new {
            id, revision = 1, date = "2026-12-16", projectId = "", project = "", projectName = "", customer = "",
            item = "轴套试压", product = "导向轴", mode = "iso", fit = "p6", diameter = "20", inner = "0",
            hub = "40", length = "20", shaftMaterial = "钢", hubMaterial = "钢", shaftE = "210", hubE = "210",
            shaftNu = "0.30", hubNu = "0.30", shaftYield = "", hubYield = "", friction = "0.12", frictionSpread = "0.02",
            lube = "轻油润滑", limit = "20"
        };
        return AssertPersonalSnapshotAsync(DesignToolsPermissions.PressFitRoute, "PF-", id, study, "fit", study.fit,
            study with { projectId = Guid.NewGuid().ToString() }, study with { length = "35" },
            study with { hub = "18" }, study with { friction = "0.02" });
    }

    private static async Task AssertPersonalSnapshotAsync(string route, string prefix, Guid id, object study,
        string key, string value, object inaccessibleProject, object changed, params object[] invalid)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var db = factory.Services.GetRequiredService<IPdmRepository>();
        var records = route + "/records";
        var save = records + "?id=" + id;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(save, study)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route+"/print", new { markup = "" })).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(db, "Engineer", DesignToolsPermissions.Use);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route+"/print", new { markup = "" })).StatusCode);
        foreach (var bad in invalid)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(save, bad)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(save, inaccessibleProject)).StatusCode);
        var timer = Stopwatch.StartNew();
        foreach (var response in await Task.WhenAll(client.PostAsJsonAsync(save, study),client.PostAsJsonAsync(save, study)))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saveMs = timer.Elapsed.TotalMilliseconds;
        var query = records + "?page=1&pageSize=20&q=" + prefix + id;
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>(query)).GetProperty("total").GetInt32());
        var queryMs = timer.Elapsed.TotalMilliseconds - saveMs;
        var content = (await client.GetFromJsonAsync<JsonElement>(records + "/" + id)).GetProperty("content").GetString()!;
        using var snapshot = JsonDocument.Parse(content);
        Assert.Equal(value, snapshot.RootElement.GetProperty(key).GetString());
        if (study is JsonObject plan)
        {
            var restored = JsonNode.Parse(content)!.AsObject();
            foreach (var field in plan.Where(p => p.Key is not ("company" or "tester")))
                Assert.True(JsonNode.DeepEquals(field.Value, restored[field.Key]), field.Key);
        }
        var totalMs = timer.Elapsed.TotalMilliseconds;
        Console.WriteLine($"{prefix}方案 {System.Text.Encoding.UTF8.GetByteCount(content)} 字节，双请求并发保存 {saveMs:F1} ms，查询 {queryMs:F1} ms，还原 {totalMs-saveMs-queryMs:F1} ms，共 {totalMs:F1} ms");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(save, changed)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(DesignToolsPermissions.MachineRoute + "/records/" + id)).StatusCode);
        using var crossCompany = new HttpRequestMessage(HttpMethod.Get, records);
        crossCompany.Headers.Add("X-Company-Id", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(crossCompany)).StatusCode);
        client.DefaultRequestHeaders.Authorization = TestToken("admin", "Administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(records + "/" + id)).StatusCode);
        var settings = await db.GetAuthorizationSettingsAsync(default);
        await db.SaveAuthorizationSettingsAsync(settings with {Templates=settings.Templates.Select(t=>t.RoleCode=="Engineer"
            ? t with {Grants=t.Grants.Where(g=>g.Permission!=DesignToolsPermissions.Use).ToArray()}:t).ToArray()},settings.Revision,default);
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(records + "/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(records)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(save, study)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route + "/print", new { markup = "" })).StatusCode);
    }

    [Fact]
    public async Task MachineCapabilityUsesExistingPermissionAndKeepsReportKindsIsolated()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var db = factory.Services.GetRequiredService<IPdmRepository>();
        var url = DesignToolsPermissions.MachineRoute;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url + "/print", new { markup = "" })).StatusCode);

        client.DefaultRequestHeaders.Authorization = TestToken("admin", "Administrator");
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url + "/print", new { markup = "" })).StatusCode);
        var id = Guid.NewGuid();
        var projectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var record = new
        {
            id, projectId, revision = 1, date = "2026-12-10", lower = "4", upper = "17", sigma = "6",
            values = Enumerable.Range(0, 50).Select(index => index % 2 == 0 ? "9" : "11").ToArray(),
            machine = new { specification = "both", cmMin = "1.67", cmkMin = "1.67" },
            @params = Array.Empty<object>(), decision = ""
        };
        var records = url + "/records";
        var saveUrl = records + "?id=" + id;
        using var invalid = await client.PostAsJsonAsync(saveUrl, record with { upper = "3" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var timer = Stopwatch.StartNew();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync(saveUrl, record)));
        foreach (var attempt in attempts)
        {
            using var response = attempt;
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
        var saved = await client.GetFromJsonAsync<JsonElement>(records + "/" + id);
        Assert.Equal("机器能力分析", saved.GetProperty("summary").GetProperty("title").GetString());
        using var content = JsonDocument.Parse(saved.GetProperty("content").GetString()!);
        Assert.Equal(50, content.RootElement.GetProperty("values").GetArrayLength());
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>(records + "?page=1&pageSize=20&q=CM-" + id)).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(DesignToolsPermissions.GageRoute + "/records/" + id)).StatusCode);
        Console.WriteLine($"Cm/Cmk 50 件，隔离内存 API 并发保存两次、还原、查询与报告隔离 {timer.ElapsedMilliseconds} ms");

        await ApiTestAuthorization.GrantRoleAsync(db, "Engineer", DesignToolsPermissions.Use);
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(records + "/" + id)).StatusCode);
        using var wrongCompany = new HttpRequestMessage(HttpMethod.Get, records);
        wrongCompany.Headers.Add("X-Company-Id", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrongCompany)).StatusCode);
        client.DefaultRequestHeaders.Authorization = TestToken("admin", "Administrator");
        var otherProject = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync(saveUrl, record with { projectId = otherProject })).StatusCode);
    }

    [Fact]
    public async Task PersonalSnapshotsScopeRetryRevocationAndInvalidInputs()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var db = factory.Services.GetRequiredService<IPdmRepository>();
        var url = DesignToolsPermissions.GageRoute;
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync(url)).StatusCode);
        void Login(string name,string role) => client.DefaultRequestHeaders.Authorization = TestToken(name,role);
        Login("engineer","Engineer");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(url)).StatusCode);
        Login("admin","Administrator");
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync(url)).StatusCode);
        var id=Guid.NewGuid();
        var payload=new {id,revision=1,values=Enumerable.Range(0,50).Select(i=>(10m+(i%5)*.001m).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray(),
            reference="10", tolerance="0.1",percent="20",sigma="6",cgMin="1.33",cgkMin="3",company="客户端填写的公司",tester="客户端填写的人员",decision="",@params=Array.Empty<object>()};
        var excluded=await client.PostAsJsonAsync(url+"/records?id="+id,new {id,values=new[]{"无效"}});
        Assert.False(excluded.IsSuccessStatusCode);
        var timer=Stopwatch.StartNew();
        var retry=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>client.PostAsJsonAsync(url+"/records?id="+id,payload)));
        foreach(var response in retry)Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        var detail=await client.GetFromJsonAsync<JsonElement>(url+"/records/"+id);
        var list=await client.GetFromJsonAsync<JsonElement>(url+"/records?offset=0");
        Assert.Equal(1,list.GetProperty("items").GetArrayLength());
        var queryUrl=url+"/records?page=1&pageSize=20";
        var queried=await client.GetFromJsonAsync<JsonElement>(queryUrl+"&q=CG-"+id);
        Assert.Equal(1,queried.GetProperty("total").GetInt32());
        Assert.Equal(id,queried.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(0,(await client.GetFromJsonAsync<JsonElement>(queryUrl+"&customer=不匹配")).GetProperty("total").GetInt32());
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>(url+"/records?page=2&pageSize=20")).GetProperty("items").EnumerateArray());
        var snapshot=JsonDocument.Parse(detail.GetProperty("content").GetString()!).RootElement;
        Assert.False(string.IsNullOrWhiteSpace(snapshot.GetProperty("company").GetString()));
        Assert.NotEqual(payload.company,snapshot.GetProperty("company").GetString());
        Assert.Equal(detail.GetProperty("summary").GetProperty("author").GetString(),snapshot.GetProperty("tester").GetString());
        Assert.NotEqual(payload.tester,snapshot.GetProperty("tester").GetString());
        Assert.Equal("量具能力分析",detail.GetProperty("summary").GetProperty("title").GetString());
        Assert.Equal(50,JsonDocument.Parse(detail.GetProperty("content").GetString()!).RootElement.GetProperty("values").GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync(url+"/print")).StatusCode);
        Console.WriteLine($"50 条读数，隔离内存 API 并发保存重试、读取、列表及打印授权总计 {timer.ElapsedMilliseconds} ms");
        var directory = await client.GetFromJsonAsync<JsonElement>("/api/authorization-center/");
        var tools = directory.GetProperty("permissions").EnumerateArray().Select(entry => entry.GetProperty("code").GetString())
            .Where(code => code?.StartsWith("design-tools.", StringComparison.Ordinal) == true);
        Assert.Equal(DesignToolsPermissions.Use, Assert.Single(tools));
        // 仅在隔离宿主内模拟项目转到其他公司。已保存的本人记录也必须重新校验项目可见性。
        var projectId=Guid.Parse("11111111-1111-1111-1111-111111111111");
        var linkedId=Guid.NewGuid();
        var linked=JsonSerializer.SerializeToNode(payload)!.AsObject();
        linked["decision"]="同意"; linked["id"]=linkedId.ToString(); linked["projectId"]=projectId.ToString();
        var linkedResponse=await client.PostAsJsonAsync(url+"/records?id="+linkedId,linked);
        Assert.True(linkedResponse.IsSuccessStatusCode,await linkedResponse.Content.ReadAsStringAsync());
        var projectUrl=$"/api/projects/{projectId}/quality-acceptance/gage-records";
        var shared=await client.GetFromJsonAsync<JsonElement>(projectUrl);
        var entry=Assert.Single(shared.GetProperty("items").EnumerateArray());
        Assert.Equal(linkedId,entry.GetProperty("id").GetGuid());
        var ownerId=entry.GetProperty("ownerId").GetGuid();
        var reportUrl=$"{projectUrl}/{ownerId}/{linkedId}";
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync($"{projectUrl}/{ownerId}/{id}")).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(db,"Engineer",PermissionCodes.ProjectView,PermissionCodes.ProjectContentView,ProjectCenterPermissions.Tab("validation-plan"));
        Login("engineer","Engineer");
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync(reportUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(url)).StatusCode);
        var readConfig=await db.GetAuthorizationSettingsAsync(default);
        var qualityTab=ProjectCenterPermissions.Tab("validation-plan");
        await db.SaveAuthorizationSettingsAsync(readConfig with {Templates=readConfig.Templates.Select(t=>t.RoleCode=="Engineer"
            ? t with {Grants=t.Grants.Where(g=>g.Permission!=qualityTab).ToArray()}:t).ToArray()},readConfig.Revision,default);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(reportUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(projectUrl)).StatusCode);
        Login("admin","Administrator");
        var projects=(System.Collections.Concurrent.ConcurrentDictionary<Guid,Project>)typeof(Upton.Pdm.Infrastructure.InMemoryPdmRepository)
            .GetField("projects",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(db)!;
        projects[projectId]=projects[projectId] with {OrganizationId=Guid.NewGuid()};
        Assert.False((await client.GetAsync(reportUrl)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(url+"/records/"+linkedId)).StatusCode);
        Assert.Equal(1,(await client.GetFromJsonAsync<JsonElement>(queryUrl)).GetProperty("total").GetInt32());
        Assert.Equal(1,(await client.GetFromJsonAsync<JsonElement>(url+"/records?offset=0")).GetProperty("items").GetArrayLength());
        var otherId=Guid.NewGuid();linked["id"]=otherId.ToString();
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsJsonAsync(url+"/records?id="+otherId,linked)).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(db,"Engineer",DesignToolsPermissions.Use);
        Login("engineer","Engineer");
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(url+"/records/"+id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync(url+"/print")).StatusCode);
        var settings=await db.GetAuthorizationSettingsAsync(default);
        var revoked=settings with {Templates=settings.Templates.Select(r=>r.RoleCode=="Administrator"?r with {Grants=r.Grants.Where(g=>g.Permission!=DesignToolsPermissions.Use).ToArray()}:r).ToArray()};
        await db.SaveAuthorizationSettingsAsync(revoked,settings.Revision,default);
        Login("admin","Administrator");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(url+"/print")).StatusCode);
        Assert.DoesNotContain(AuthorizationMigration.UnifyDesignTools(await db.GetAuthorizationSettingsAsync(default)).Templates.Single(r=>r.RoleCode=="Administrator").Grants,g=>g.Permission==DesignToolsPermissions.Use);
    }

    [Fact]
    public async Task SingleGrantEnablesBothToolsAndAllCycleTimeOperations()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var db = factory.Services.GetRequiredService<IPdmRepository>();
        var exportRoutes = new[]
        {
            DesignToolsPermissions.CycleTimeRoute + "/print",
            DesignToolsPermissions.GageRoute + "/print"
        };
        var routes = DesignToolsPermissions.Definition.Routes.Concat(exportRoutes.Select(path => new FunctionRoute("POST", path)));
        foreach (var path in exportRoutes)
        {
            using var anonymous = await client.PostAsJsonAsync(path, new { markup = "" });
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }
        var id = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");
        async Task AssertForbidden()
        {
            foreach (var route in routes)
            {
                using var request = new HttpRequestMessage(new HttpMethod(route.Method),
                    route.Path.Replace("{id:guid}", id.ToString()) + (route.Path.EndsWith("/records") ? "?offset=0" : ""));
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
        }
        await AssertForbidden();
        await ApiTestAuthorization.GrantRoleAsync(db, "Engineer", DesignToolsPermissions.Use);

        var timer = Stopwatch.StartNew();
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(DesignToolsPermissions.CycleTimeRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(DesignToolsPermissions.GageRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(DesignToolsPermissions.GageRoute + "/print")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(DesignToolsPermissions.GageRoute + "/records?offset=0")).StatusCode);
        foreach (var path in exportRoutes)
        {
            using var badContent = await client.PostAsJsonAsync(path, new { markup = "" });
            Assert.Equal(HttpStatusCode.BadRequest, badContent.StatusCode);
            var problem = await badContent.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("报告内容格式无效，请刷新页面后重新导出。", problem.GetProperty("title").GetString());
            using var wrongCompany = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { markup = "" }) };
            wrongCompany.Headers.Add("X-Company-Id", Guid.NewGuid().ToString());
            using var denied = await client.SendAsync(wrongCompany);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        var collection = CycleTimeSchemeRoutes.Collection;
        var detail = collection + "/" + id;
        var scheme = new { id, scheme = new { version = 2, project = new { number = "QA-01", name = "节拍验证" }, steps = Array.Empty<object>() } };
        using var saved = await client.PostAsJsonAsync(collection, scheme);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var record = await saved.Content.ReadFromJsonAsync<CycleTimeSchemeSummary>();
        Assert.Equal(id, record!.Id);
        using var retry = await client.PostAsJsonAsync(collection, scheme);
        Assert.Equal(record.SavedAt, (await retry.Content.ReadFromJsonAsync<CycleTimeSchemeSummary>())!.SavedAt);
        Assert.Equal(1, (await client.GetFromJsonAsync<CycleTimeSchemePage>(collection))!.Total);

        client.DefaultRequestHeaders.Authorization = TestToken("admin", "Administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(detail)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(detail + "?expectedSavedAt=" + Uri.EscapeDataString(record.SavedAt.ToString("O")))).StatusCode);
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");

        var changes = new { items = new[] { new { id, expectedSavedAt = record.SavedAt } }, changes = new { productName = "已编辑" } };
        using var edited = await client.PatchAsJsonAsync(CycleTimeSchemeRoutes.Batch, changes);
        Assert.True(edited.IsSuccessStatusCode, await edited.Content.ReadAsStringAsync());
        var updated = await client.GetFromJsonAsync<CycleTimeSchemeSummary>(detail);
        Assert.Equal("已编辑", updated!.ProductName);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(detail + "?expectedSavedAt=" + Uri.EscapeDataString(record.SavedAt.ToString("O")))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(detail + "?expectedSavedAt=" + Uri.EscapeDataString(updated.SavedAt.ToString("O")))).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<CycleTimeSchemePage>(collection))!.Total);
        Console.WriteLine($"节拍方案 1 项，隔离内存 API 使用两种工具、查存、重试、批量编辑、隔离和删除总计 {timer.ElapsedMilliseconds} ms");

        var settings = await db.GetAuthorizationSettingsAsync(default);
        var revoked = settings with
        {
            Templates = settings.Templates.Select(role => role.RoleCode == "Engineer"
                ? role with { Grants = role.Grants.Where(grant => grant.Permission != DesignToolsPermissions.Use).ToArray() }
                : role).ToArray()
        };
        await db.SaveAuthorizationSettingsAsync(revoked, settings.Revision, default);
        await AssertForbidden();
    }

    [Fact]
    public void MigrationCarriesOnlyExistingEntryScopesAndRunsOnce()
    {
        var company = Guid.NewGuid();
        var secondCompany = Guid.NewGuid();
        var thirdCompany = Guid.NewGuid();
        var engineer = new UserAccount(Guid.NewGuid(), "engineer", "工程师", "unused", UserRole.Engineer, true, CompanyId: company);
        var settings = new AuthorizationSettings(5,
        [
            new("engineer", "工程师", "",
            [
                new("design-tools.cycle-time.use", [AuthorizationActions.CompanyScope(company)]),
                new("design-tools.gage.use", [AuthorizationActions.CompanyScope(secondCompany)]),
                new("design-tools.cycle-time.schemes.delete", ["company"])
            ], "Engineer"),
            new("viewer", "查看员", "", [new("design-tools.gage.history", ["company"])], "ProductionViewer"),
            new("administrator", "系统管理员", "", [], "Administrator")
        ], [], [], DateTimeOffset.UtcNow);
        var migrated = AuthorizationMigration.UnifyDesignTools(settings);
        Assert.True(migrated.DesignToolsUnifiedApplied);
        Assert.True(AuthorizationPolicy.GlobalAllows(migrated, engineer, company, DesignToolsPermissions.Use));
        Assert.True(AuthorizationPolicy.GlobalAllows(migrated, engineer, secondCompany, DesignToolsPermissions.Use));
        Assert.False(AuthorizationPolicy.GlobalAllows(migrated, engineer, thirdCompany, DesignToolsPermissions.Use));
        Assert.Empty(migrated.Templates[1].Grants);
        Assert.Equal(DesignToolsPermissions.Use, Assert.Single(migrated.Templates[2].Grants).Permission);
        var revoked = migrated with { Templates = [migrated.Templates[0] with { Grants = [] }, .. migrated.Templates.Skip(1)] };
        Assert.Same(revoked, AuthorizationMigration.UnifyDesignTools(revoked));
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, engineer, company, DesignToolsPermissions.Use));
    }
    [Fact]
    public void GrrMigrationRetiresOnlyTheLegacyGrantAndDoesNotRestoreRevokedAccess()
    {
        const string legacyGrant = "design-tools.grr.use";
        var company = Guid.NewGuid();
        var user = new UserAccount(Guid.NewGuid(), "engineer", "工程师", "unused", UserRole.Engineer, true, CompanyId: company);
        var companyScope = AuthorizationActions.CompanyScope(company);
        var settings = new AuthorizationSettings(5,
        [
            new("engineer", "工程师", "", [new(DesignToolsPermissions.Use, [companyScope]), new(legacyGrant, ["company"])], "Engineer"),
            new("administrator", "系统管理员", "", [new(legacyGrant, ["company"])], "Administrator")
        ], [], [], DateTimeOffset.UtcNow) with { DesignToolsUnifiedApplied = true };

        var migrated = AuthorizationMigration.RetireGrrPermission(settings);

        Assert.True(migrated.GrrPermissionRetired);
        Assert.Equal(settings.Templates[0].Grants[0], Assert.Single(migrated.Templates[0].Grants));
        Assert.Empty(migrated.Templates[1].Grants);
        Assert.True(AuthorizationPolicy.GlobalAllows(migrated, user, company, DesignToolsPermissions.Use));
        Assert.False(AuthorizationPolicy.GlobalAllows(migrated, user, Guid.NewGuid(), DesignToolsPermissions.Use));
        var revoked = migrated with { Templates = [migrated.Templates[0] with { Grants = [] }, migrated.Templates[1]] };
        Assert.Same(revoked, AuthorizationMigration.RetireGrrPermission(revoked));
        Assert.False(AuthorizationPolicy.GlobalAllows(revoked, user, company, DesignToolsPermissions.Use));
    }

    [Fact]
    public async Task GrrSnapshotsRetainRulesAndEnforceCompanyProjectAndRevocableGrant()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var db = factory.Services.GetRequiredService<IPdmRepository>();
        var route = DesignToolsPermissions.GrrRoute;
        var projectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var company = (await db.FindProjectAsync(projectId, default))!.OrganizationId!.Value;
        await db.CreateUserAsync(new(Guid.NewGuid(), "grr-a", "张伟", "unused", UserRole.Engineer, true, CompanyId: company), default);
        await db.CreateUserAsync(new(Guid.NewGuid(), "grr-b", "王敏", "unused", UserRole.Engineer, true, CompanyId: company), default);
        await db.CreateUserAsync(new(Guid.NewGuid(), "grr-external", "外部人员", "unused", UserRole.Engineer, true, CompanyId: Guid.NewGuid()), default);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route + "/operators")).StatusCode);
        client.DefaultRequestHeaders.Authorization = TestToken("engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route + "/operators")).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(db, "Engineer", DesignToolsPermissions.Use);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(route + "/operators")).StatusCode);

        client.DefaultRequestHeaders.Authorization = TestToken("admin", "Administrator");
        var options = await client.GetFromJsonAsync<JsonElement>(route + "/operators");
        Assert.Contains(options.EnumerateArray(), option => option.GetProperty("id").GetString() == "grr-a");
        Assert.DoesNotContain(options.EnumerateArray(), option => option.GetProperty("id").GetString() == "grr-external");
        var id = Guid.NewGuid();
        var study = JsonSerializer.SerializeToNode(new
        {
            id, revision = 1, date = "2026-12-10", projectId, project = "QA-01", projectName = "测试项目",
            customer = "", code = "QA-02", product = "定位轴", item = "泄漏率", unit = "mL/min", device = "气密仪", serial = "",
            method = "anova", alpha = "0.05", spec = "upper", lower = "", upper = "0.5", width = "", sigma = "6",
            preset = "custom", rule = new { basis = "tolerance", pass = "12", warn = "25", passInclusive = true, warnInclusive = true, ndc = "5", requireNdc = true },
            template = "leak", leak = new { pressure = "20", pressureUnit = "kPa", fill = "1", stabilize = "2", test = "3", exhaust = "" },
            trials = 3, operators = new[] { "grr-a", "grr-b" }, operatorNames = new[] { "伪造人员", "伪造人员" },
            parts = Enumerable.Range(1, 10).Select(index => new
            {
                label = index.ToString(),
                values = new[] { new[] { "0.1", "0.12", "0.13" }, new[] { "0.12", "0.13", "0.14" } }
            }).ToArray(),
            decision = "同意", note = "按客户要求"
        })!.AsObject();
        study["projectId"] = projectId.ToString();
        var url = route + "/records?id=" + id;
        var timer = Stopwatch.StartNew();
        var retries = await Task.WhenAll(client.PostAsJsonAsync(url, study), client.PostAsJsonAsync(url, study));
        foreach (var response in retries)
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var history = await client.GetFromJsonAsync<GageHistoryPage>(route + "/records?page=1&pageSize=20&q=GRR-" + id);
        Assert.Equal(id, Assert.Single(history!.Items).Id);
        var record = await client.GetFromJsonAsync<GageRecord>(route + "/records/" + id);
        using var saved = JsonDocument.Parse(record!.Content);
        Assert.Equal("张伟", saved.RootElement.GetProperty("operatorNames")[0].GetString());
        Assert.Equal("12", saved.RootElement.GetProperty("rule").GetProperty("pass").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(DesignToolsPermissions.GageRoute + "/records/" + id)).StatusCode);
        var projectRoute = $"/api/projects/{projectId}/quality-acceptance/grr-records";
        var projectRows = await client.GetFromJsonAsync<JsonElement>(projectRoute);
        Assert.Single(projectRows.GetProperty("items").EnumerateArray());
        Console.WriteLine($"GRR 隔离 API，60 条读数，两次并发保存、查询、详情、Cg/Cgk 隔离和项目查询共 {timer.ElapsedMilliseconds} ms");

        var optionalAssignments = new (string[] Accounts, string[] Names)[]
        {
            (["", ""], ["", ""]),
            (["grr-a", ""], ["张伟", ""]),
            (["grr-a", "grr-a"], ["张伟", "张伟"]),
        };
        timer.Restart();
        foreach (var (accounts, names) in optionalAssignments)
        {
            var optional = study.DeepClone().AsObject();
            var optionalId = Guid.NewGuid();
            optional["id"] = optionalId.ToString();
            optional["operators"] = JsonSerializer.SerializeToNode(accounts);
            using var response = await client.PostAsJsonAsync(route + "/records?id=" + optionalId, optional);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var stored = await client.GetFromJsonAsync<GageRecord>(route + "/records/" + optionalId);
            using var snapshot = JsonDocument.Parse(stored!.Content);
            Assert.Equal(accounts, snapshot.RootElement.GetProperty("operators").Deserialize<string[]>());
            Assert.Equal(names, snapshot.RootElement.GetProperty("operatorNames").Deserialize<string[]>());
        }
        Console.WriteLine($"GRR 60 条读数的匿名、部分选择和重复测量员各保存并读取一次，共 {timer.ElapsedMilliseconds} ms");

        var external = study.DeepClone().AsObject();
        var externalId = Guid.NewGuid();
        external["id"] = externalId.ToString();
        external["operators"] = JsonSerializer.SerializeToNode(new[] { "grr-a", "grr-external" });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route + "/records?id=" + externalId, external)).StatusCode);
        study["note"] = "改写历史报告";
        Assert.False((await client.PostAsJsonAsync(url, study)).IsSuccessStatusCode);

        var settings = await db.GetAuthorizationSettingsAsync(default);
        var revoked = settings with { Templates = settings.Templates.Select(role => role.RoleCode == "Administrator"
            ? role with { Grants = role.Grants.Where(grant => grant.Permission != DesignToolsPermissions.Use).ToArray() }
            : role).ToArray() };
        await db.SaveAuthorizationSettingsAsync(revoked, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(projectRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route + "/print", new { markup = "" })).StatusCode);
        Assert.DoesNotContain(AuthorizationMigration.RetireGrrPermission(await db.GetAuthorizationSettingsAsync(default))
            .Templates.Single(role => role.RoleCode == "Administrator").Grants, grant => grant.Permission == DesignToolsPermissions.Use);
    }

    private static System.Net.Http.Headers.AuthenticationHeaderValue TestToken(string name,string role)
    {
        var token=new System.IdentityModel.Tokens.Jwt.JwtSecurityToken("upton-pdm","upton-pdm-clients",
            [new(System.Security.Claims.ClaimTypes.Name,name),new(System.Security.Claims.ClaimTypes.Role,role)],expires:DateTime.UtcNow.AddMinutes(5),
            signingCredentials:new(new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256));
        return new("Bearer",new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(token));
    }
}
