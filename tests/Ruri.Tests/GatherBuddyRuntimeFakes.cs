using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace GatherBuddy;

public sealed class GatherBuddyRuntimeSurface
{
    private readonly PropertyInfo _gameData;
    private readonly PropertyInfo _uptimeManager;

    private GatherBuddyRuntimeSurface(Type rootType)
    {
        _gameData = rootType.GetProperty("GameData")!;
        _uptimeManager = rootType.GetProperty("UptimeManager")!;
    }

    public static GatherBuddyRuntimeSurface Create()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"GatherBuddy.RuntimeFake.{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("main");
        var type = module.DefineType(
            "GatherBuddy.GatherBuddy",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        DefineStaticObjectProperty(type, "GameData");
        DefineStaticObjectProperty(type, "UptimeManager");
        return new GatherBuddyRuntimeSurface(type.CreateType()!);
    }

    public void SetGameData(object? value) => _gameData.SetValue(null, value);
    public void SetUptimeManager(object? value) => _uptimeManager.SetValue(null, value);

    private static void DefineStaticObjectProperty(TypeBuilder type, string name)
    {
        var field = type.DefineField("_" + name, typeof(object), FieldAttributes.Private | FieldAttributes.Static);
        var property = type.DefineProperty(name, PropertyAttributes.None, typeof(object), Type.EmptyTypes);
        var getter = type.DefineMethod(
            "get_" + name,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName,
            typeof(object),
            Type.EmptyTypes);
        var getterIl = getter.GetILGenerator();
        getterIl.Emit(OpCodes.Ldsfld, field);
        getterIl.Emit(OpCodes.Ret);
        var setter = type.DefineMethod(
            "set_" + name,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName,
            typeof(void),
            [typeof(object)]);
        var setterIl = setter.GetILGenerator();
        setterIl.Emit(OpCodes.Ldarg_0);
        setterIl.Emit(OpCodes.Stsfld, field);
        setterIl.Emit(OpCodes.Ret);
        property.SetGetMethod(getter);
        property.SetSetMethod(setter);
    }
}

public sealed class FakeGameData
{
    public Dictionary<uint, FakeFish> Fishes { get; } = new();
}

public sealed class FakeFish
{
    public string Name { get; init; } = string.Empty;
    public FakeBait InitialBait { get; init; } = new();
    public List<FakeFishingSpot> FishingSpots { get; } = [];
}

public sealed class FakeBait
{
    public uint Id { get; init; }
    public string Name { get; init; } = string.Empty;
}

public sealed class FakeFishingSpot
{
    public uint Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public FakeTerritory Territory { get; init; } = new();
    public FakeAetheryte? ClosestAetheryte { get; init; }
    public Dictionary<uint, List<System.Numerics.Vector3>> WorldPositions { get; } = new();
    public int IntegralXCoord { get; init; }
    public int IntegralYCoord { get; init; }
    public float Radius { get; init; }
    public uint SheetId => Id;
}

public sealed class FakeTerritory
{
    public uint Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public float SizeFactor { get; init; } = 1f;
    public FakeTerritoryData Data { get; init; } = new();
}

public sealed class FakeTerritoryData
{
    public FakeMap Map { get; init; } = new();
}

public sealed class FakeMap
{
    public uint RowId { get; init; }
    public short OffsetX { get; init; }
    public short OffsetY { get; init; }
}

public sealed class FakeAetheryte
{
    public uint Id { get; init; }
    public string Name { get; init; } = string.Empty;
}
