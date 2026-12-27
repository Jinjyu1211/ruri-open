using System;
using System.Collections.Generic;
using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public sealed class DailyRoutinesRetainerContractTests
{
    [Fact]
    public void TryCreate_RequiresEnabledAutomaticPricingHook()
    {
        var module = FakeModule.Create();
        module.Config.AutoPriceAdjustWhenNewOnSale = false;

        var success = DailyRoutinesRetainerContract.TryCreate(module, out _, out var error);

        Assert.False(success);
        Assert.Contains("上架时自动修改价格", error, StringComparison.Ordinal);

        module.Config.AutoPriceAdjustWhenNewOnSale = true;
        module.PriceWorker.Hook.IsEnabled = false;
        success = DailyRoutinesRetainerContract.TryCreate(module, out _, out error);

        Assert.False(success);
        Assert.Contains("Hook", error, StringComparison.Ordinal);
    }

    [Fact]
    public void IsBusy_ObservesEveryDailyRoutinesWorker()
    {
        var module = FakeModule.Create();
        Assert.True(DailyRoutinesRetainerContract.TryCreate(module, out var contract, out var error), error);
        Assert.False(contract!.IsBusy);

        module.OtherWorker.Busy = true;

        Assert.True(contract.IsBusy);
    }

    [Fact]
    public void BeginQuantityOverride_UsesQualityFallbackAndRestoresExactValue()
    {
        var module = FakeModule.Create();
        var hqDefault = module.Config.ItemConfigs["0_HQ"];
        hqDefault.UpshelfCount = 37;
        Assert.True(DailyRoutinesRetainerContract.TryCreate(module, out var contract, out var error), error);

        using (contract!.BeginQuantityOverride(44123, hq: true, quantity: 6))
            Assert.Equal(6, hqDefault.UpshelfCount);

        Assert.Equal(37, hqDefault.UpshelfCount);
    }

    [Fact]
    public void BeginQuantityOverride_PrefersItemSpecificConfiguration()
    {
        var module = FakeModule.Create();
        var item = new FakeItemConfig { UpshelfCount = 12 };
        module.Config.ItemConfigs["99_NQ"] = item;
        Assert.True(DailyRoutinesRetainerContract.TryCreate(module, out var contract, out var error), error);

        using (contract!.BeginQuantityOverride(99, hq: false, quantity: 3))
            Assert.Equal(3, item.UpshelfCount);

        Assert.Equal(12, item.UpshelfCount);
        Assert.Equal(88, module.Config.ItemConfigs["0_NQ"].UpshelfCount);
    }

    [Fact]
    public void TryCreate_FindsRenamedMembersByStableTraits()
    {
        var module = new Xq7Module();
        module.Config.ItemConfigs["0_HQ"].UpshelfCount = 5;

        Assert.True(DailyRoutinesRetainerContract.TryCreate(module, out var contract, out var error, "2.2.8.0"), error);
        Assert.False(contract!.IsBusy);

        module.Other.Busy = true;
        Assert.True(contract.IsBusy);
        module.Other.Busy = false;

        // The task queue alone is enough, whatever the renamed method answers.
        module.Price.Queue.IsBusy = true;
        Assert.True(contract.IsBusy);
        module.Price.Queue.IsBusy = false;
        Assert.False(contract.IsBusy);

        using (contract.BeginQuantityOverride(44123, hq: true, quantity: 2))
            Assert.Equal(2, module.Config.ItemConfigs["0_HQ"].UpshelfCount);
        Assert.Equal(5, module.Config.ItemConfigs["0_HQ"].UpshelfCount);

        module.Price.Enabled = false;
        Assert.False(DailyRoutinesRetainerContract.TryCreate(module, out _, out error));
        Assert.Contains("Hook", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreate_RefusesAmbiguousOrMissingRenamedMembers()
    {
        AssertRefused(new TwoArraysModule(), "雇员任务列表有多个候选");
        AssertRefused(new TwoPredicatesModule(), "忙碌状态有多个候选");
        AssertRefused(new TwoHooksModule(), "负责改价的雇员任务有多个候选");
        AssertRefused(new NoHookModule(), "找不到负责改价的雇员任务");
        AssertRefused(new NoQueueModule(), "TaskHelper");
        AssertRefused(new object(), "找不到雇员任务列表");
    }

    private static void AssertRefused(object module, string reason)
    {
        Assert.False(DailyRoutinesRetainerContract.TryCreate(module, out var contract, out var error, "9.9.9.9"));
        Assert.Null(contract);
        Assert.Contains(reason, error, StringComparison.Ordinal);
        Assert.Contains("DailyRoutines 9.9.9.9", error, StringComparison.Ordinal);
    }

    // Shapes below follow the metadata of the obfuscated DailyRoutines 2.2.8.0 build: private
    // names are noise, nesting, abstractness, field types and saved config members are kept.
    private delegate void MoveToRetainerMarket();

    private sealed class Hook<T>(bool enabled)
        where T : Delegate
    {
        public bool IsEnabled { get; set; } = enabled;
    }

    private sealed class TaskHelper
    {
        public bool IsBusy { get; set; }
    }

#pragma warning disable CS0414, CS0169, IDE0051, IDE0052 // read through reflection only
    private sealed class Xq7Module
    {
        private readonly Aa0[] kVZ;
        private readonly FakeConfig pWF = new();
        private readonly int[] lqc = [1];

        public Xq7Module() => kVZ = [Other, Price];

        public Bb1 Other { get; } = new();
        public Cc2 Price { get; } = new();
        public FakeConfig Config => pWF;

        public abstract class Aa0
        {
            public abstract bool jHl();
            public virtual bool j34() => true;
            public abstract void Init();
        }

        public sealed class Bb1 : Aa0
        {
            public bool Busy { get; set; }
            public override bool jHl() => Busy;
            public override void Init() { }
        }

        public sealed class Cc2 : Aa0
        {
            private readonly Hook<MoveToRetainerMarket> xyz = new(true);
            private readonly TaskHelper uvw = new();
            public bool Enabled { set => xyz.IsEnabled = value; }
            public TaskHelper Queue => uvw;
            public override bool jHl() => false;
            public override void Init() { }
        }
    }

    private sealed class TwoArraysModule
    {
        private readonly Worker[] a = [new Worker1()];
        private readonly Worker[] b = [new Worker1()];
        private readonly FakeConfig c = new();

        private abstract class Worker
        {
            public abstract bool x();
        }

        private sealed class Worker1 : Worker
        {
            private readonly Hook<MoveToRetainerMarket> h = new(true);
            private readonly TaskHelper t = new();
            public override bool x() => false;
        }
    }

    private sealed class TwoPredicatesModule
    {
        private readonly Worker[] a = [new Worker1()];
        private readonly FakeConfig c = new();

        private abstract class Worker
        {
            public abstract bool x();
            public abstract bool y();
        }

        private sealed class Worker1 : Worker
        {
            private readonly Hook<MoveToRetainerMarket> h = new(true);
            private readonly TaskHelper t = new();
            public override bool x() => false;
            public override bool y() => false;
        }
    }

    private sealed class TwoHooksModule
    {
        private readonly Worker[] a = [new Worker1(), new Worker1()];
        private readonly FakeConfig c = new();

        private abstract class Worker
        {
            public abstract bool x();
        }

        private sealed class Worker1 : Worker
        {
            private readonly Hook<MoveToRetainerMarket> h = new(true);
            private readonly TaskHelper t = new();
            public override bool x() => false;
        }
    }

    private sealed class NoHookModule
    {
        private readonly Worker[] a = [new Worker1()];
        private readonly FakeConfig c = new();

        private abstract class Worker
        {
            public abstract bool x();
        }

        private sealed class Worker1 : Worker
        {
            private readonly Hook<Action> h = new(true);
            private readonly TaskHelper t = new();
            public override bool x() => false;
        }
    }

    private sealed class NoQueueModule
    {
        private readonly Worker[] a = [new Worker1()];
        private readonly FakeConfig c = new();

        private abstract class Worker
        {
            public abstract bool x();
        }

        private sealed class Worker1 : Worker
        {
            private readonly Hook<MoveToRetainerMarket> h = new(true);
            public override bool x() => false;
        }
    }

#pragma warning restore CS0414, CS0169, IDE0051, IDE0052

    private sealed class FakeModule
    {
        private readonly object[] workers;
        private readonly FakeConfig config;

        private FakeModule(
            PriceAdjustWorker priceWorker,
            FakeOtherWorker otherWorker,
            FakeConfig config)
        {
            PriceWorker = priceWorker;
            OtherWorker = otherWorker;
            this.config = config;
            workers = [otherWorker, priceWorker];
        }

        public PriceAdjustWorker PriceWorker { get; }
        public FakeOtherWorker OtherWorker { get; }
        public FakeConfig Config => config;

        public static FakeModule Create()
        {
            var price = new PriceAdjustWorker();
            var other = new FakeOtherWorker();
            var config = new FakeConfig();
            return new FakeModule(price, other, config);
        }
    }

    private sealed class FakeConfig
    {
        public bool AutoPriceAdjustWhenNewOnSale = true;
        public Dictionary<string, FakeItemConfig> ItemConfigs = new()
        {
            ["0_NQ"] = new FakeItemConfig { UpshelfCount = 88 },
            ["0_HQ"] = new FakeItemConfig { UpshelfCount = 99 },
        };
    }

    private sealed class FakeItemConfig
    {
        public int UpshelfCount { get; set; }
    }

    private abstract class FakeWorker
    {
        public bool Busy { get; set; }
        public bool IsWorkerBusy() => Busy;
    }

    private sealed class FakeOtherWorker : FakeWorker;

    private sealed class PriceAdjustWorker : FakeWorker
    {
        private readonly FakeHook MoveToRetainerMarketHook = new();
        public FakeHook Hook => MoveToRetainerMarketHook;
    }

    private sealed class FakeHook
    {
        public bool IsEnabled { get; set; } = true;
    }
}
