// AddressLookupAaScriptGeneratorTests.cs — shape of the generated script.
//
// Pin every load-bearing piece of the parent AA script + the child
// records: no bridge guard, registersymbol/dq/dealloc shape, sanitized
// symbol name (dots/slashes from class name don't leak through), CLR
// → CE TVariableType mapping for primitives + enums + unknown,
// exact-vs-nearest field labelling.

using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class AddressLookupAaScriptGeneratorTests
{
    private static AddressLookupRequest BasicReq(AddressLookupField? field = null,
                                                 AddressLookupField? nearest = null,
                                                 string instance = "0x000002201761E3D0",
                                                 string className = "PLY_WORK",
                                                 string? @namespace = "MainGame",
                                                 int pointerSize = 8) =>
        new()
        {
            Instance     = instance,
            ClassName    = className,
            Namespace    = @namespace,
            Field        = field,
            NearestField = nearest,
            PointerSize  = pointerSize,
        };

    [Fact]
    public void Build_ParentScript_IsPureAsm_WithoutRedundantBridgeGuard()
    {
        // AddressLookup only uses {$asm} alloc/registersymbol/dq, so it
        // must not gate on the Lua bridge or emit an unnecessary {$lua} block.
        var p = AddressLookupAaScriptGenerator.Build(BasicReq());

        Assert.DoesNotContain("discrete_bridgeLoaded", p.ParentScript);
        Assert.DoesNotContain("{$lua}", p.ParentScript);
        // alloc + registersymbol + dq + matching unregister/dealloc on DISABLE.
        string symbol = Regex.Match(p.ParentScript, @"(?<=alloc\()\w+").Value;
        Assert.Matches("^DiscreteAt_PLY_WORK_000002201761E3D0_[0-9A-F]{8}$", symbol);
        Assert.Contains($"alloc({symbol}, 8)", p.ParentScript);
        Assert.Contains($"registersymbol({symbol})", p.ParentScript);
        Assert.Contains("dq 0x000002201761E3D0", p.ParentScript);
        Assert.Contains($"unregistersymbol({symbol})", p.ParentScript);
        Assert.Contains($"dealloc({symbol})", p.ParentScript);

        // ENABLE precedes DISABLE.
        Assert.True(p.ParentScript.IndexOf("[ENABLE]", StringComparison.Ordinal)
                  < p.ParentScript.IndexOf("[DISABLE]", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_EveryEntry_HasASymbolOfItsOwn_InEachPlaceThatNamesIt()
    {
        AddressLookupField hp = new() { Name = "hp", Type = "System.Int32", Offset = 0x10, Size = 4 };
        AddressLookupField mp = new() { Name = "mp", Type = "System.String", Offset = 0x18, Size = 8 };
        var payloads = new[] { hp, mp, hp }.Select(f => AddressLookupAaScriptGenerator.Build(BasicReq(f))).ToList();

        // CE compares symbol names without regard to case.
        Assert.Equal(3, payloads.Select(p => p.ChildRecords[0].Address).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (AddressLookupAaPayload p in payloads)
        {
            string symbol = Assert.Single(p.ChildRecords).Address;
            Assert.Equal([symbol], Regex.Matches(p.ParentScript, @"DiscreteAt_\w+").Select(m => m.Value).Distinct());
            Assert.Equal(5, Regex.Matches(p.ParentScript, symbol).Count);
            Assert.Equal(symbol, p.ToRecordTree()[1].Address);
            Assert.Contains($"<Address>{symbol}</Address>", p.ToCeXml());
        }
    }

    [Fact]
    public void Build_ParentDescription_IncludesNamespaceClassAndAddress()
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq());
        Assert.Equal("Discrete: MainGame.PLY_WORK @ 0x000002201761E3D0",
                     p.ParentDescription);
    }

    [Fact]
    public void Build_ParentDescription_OmitsNamespaceWhenEmpty()
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(@namespace: ""));
        Assert.Equal("Discrete: PLY_WORK @ 0x000002201761E3D0", p.ParentDescription);
    }

    [Fact]
    public void Build_StripsHexPrefix_AndUppercases()
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(instance: "0xdeadbeef"));
        Assert.Contains("dq 0xDEADBEEF", p.ParentScript);
        Assert.Contains("DiscreteAt_PLY_WORK_DEADBEEF", p.ParentScript);
    }

    [Fact]
    public void Build_SanitizesNonIdentifierChars_InClassName()
    {
        // Nested type "Outer/Inner" + namespace dots would crash CE's
        // assembler if they leaked into the symbol name. Sanitize maps
        // every non-[A-Za-z0-9_] to '_'.
        var p = AddressLookupAaScriptGenerator.Build(
            BasicReq(className: "Outer/Inner"));
        Assert.Contains("DiscreteAt_Outer_Inner_", p.ParentScript);
        Assert.DoesNotContain("/Inner_", p.ParentScript); // no slashes
    }

    [Fact]
    public void Build_NoFieldAtAll_YieldsZeroChildRecords()
    {
        // whatIsAt found a class but no field info available — register
        // the symbol and let the user add their own children in CE.
        var p = AddressLookupAaScriptGenerator.Build(BasicReq());
        Assert.Empty(p.ChildRecords);
    }

    [Fact]
    public void Build_ExactFieldMatch_YieldsOneChildWithCorrectMapping()
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(field: new AddressLookupField
        {
            Name   = "HP",
            Type   = "System.Int32",
            Offset = 0x10,
            Size   = 4,
        }));

        var child = Assert.Single(p.ChildRecords);
        Assert.Equal("HP @+0x10  (System.Int32, 4B)", child.Description);
        Assert.StartsWith("DiscreteAt_PLY_WORK_000002201761E3D0_", child.Address);
        Assert.Equal(CeValueType.Dword, child.ValueType);
        Assert.True(child.IsSigned);
        Assert.Equal(new[] { 0x10 }, child.Offsets);
        // Description must NOT carry the "[closest below]" tag — that's
        // reserved for the nearestField fallback path.
        Assert.DoesNotContain("[closest below]", child.Description);
    }

    [Fact]
    public void Build_NoExactFieldButNearest_LabelsAsClosestBelow()
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(nearest: new AddressLookupField
        {
            Name   = "MP",
            Type   = "System.Single",
            Offset = 0x14,
            Size   = 4,
        }));

        var child = Assert.Single(p.ChildRecords);
        Assert.Contains("MP @+0x14",      child.Description);
        Assert.Contains("[closest below]", child.Description);
        Assert.Equal(CeValueType.Single,  child.ValueType);
        Assert.False(child.IsSigned);
    }

    [Fact]
    public void Build_PrefersExactFieldOverNearest()
    {
        // When both Field and NearestField are present (rare but
        // possible), the exact match wins — emitting both would
        // confuse the user with two rows for one offset.
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(
            field: new AddressLookupField { Name = "exact", Type = "System.Byte", Offset = 1, Size = 1 },
            nearest: new AddressLookupField { Name = "nearest", Type = "System.Byte", Offset = 0, Size = 1 }));
        var child = Assert.Single(p.ChildRecords);
        Assert.Contains("exact", child.Description);
        Assert.DoesNotContain("nearest", child.Description);
    }

    [Theory]
    [InlineData("System.Boolean", CeValueType.Byte,           false)]
    [InlineData("System.Byte",    CeValueType.Byte,           false)]
    [InlineData("System.SByte",   CeValueType.Byte,           true)]
    [InlineData("System.Int16",   CeValueType.Word,           true)]
    [InlineData("System.UInt16",  CeValueType.Word,           false)]
    [InlineData("System.Char",    CeValueType.Word,           false)]
    [InlineData("System.Int32",   CeValueType.Dword,          true)]
    [InlineData("System.UInt32",  CeValueType.Dword,          false)]
    [InlineData("System.Int64",   CeValueType.Qword,          true)]
    [InlineData("System.UInt64",  CeValueType.Qword,          false)]
    [InlineData("System.IntPtr",  CeValueType.Qword,          false)]
    [InlineData("System.Single",  CeValueType.Single,         false)]
    [InlineData("System.Double",  CeValueType.Double,         false)]
    [InlineData("System.String",  CeValueType.UnicodeString,  false)]
    [InlineData("MyNs.MyClass",   CeValueType.Qword,          false)] // pointer fallback
    public void Build_MapsClrTypesToExpectedCeValueType(string clrType, CeValueType expected, bool expectSigned)
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(field: new AddressLookupField
        {
            Name = "f", Type = clrType, Offset = 0, Size = 4,
        }));
        var child = Assert.Single(p.ChildRecords);
        Assert.Equal(expected,     child.ValueType);
        Assert.Equal(expectSigned, child.IsSigned);
    }

    [Fact]
    public void Build_EnumField_UsesUnderlyingTypeForCeMapping()
    {
        // Enums of underlying System.UInt16 should render as CE Word
        // unsigned (NOT default to Qword from the unrecognised enum
        // type name).
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(field: new AddressLookupField
        {
            Name           = "state",
            Type           = "MyNs.MyEnum",
            Offset         = 0x20,
            Size           = 2,
            IsEnum         = true,
            UnderlyingType = "System.UInt16",
        }));
        var child = Assert.Single(p.ChildRecords);
        Assert.Equal(CeValueType.Word, child.ValueType);
        Assert.False(child.IsSigned);
    }

    [Fact]
    public void Build_RejectsMissingRequiredFields()
    {
        Assert.Throws<ArgumentNullException>(() => AddressLookupAaScriptGenerator.Build(null!));
        Assert.Throws<ArgumentException>(() => AddressLookupAaScriptGenerator.Build(
            new AddressLookupRequest { Instance = "", ClassName = "C" }));
        Assert.Throws<ArgumentException>(() => AddressLookupAaScriptGenerator.Build(
            new AddressLookupRequest { Instance = "0x10", ClassName = "" }));
    }

    [Fact]
    public void Build_DoesNotEmitLuaBlock_SoLuaEngineNeverPops()
    {
        // Pure-{$asm} AA script runs no Lua, so it never opens CE's Lua
        // Engine and needs neither DISCRETE_HAD_ERROR reset nor close-tail.
        var p = AddressLookupAaScriptGenerator.Build(BasicReq());

        Assert.DoesNotContain("{$lua}", p.ParentScript);
        Assert.DoesNotContain("getLuaEngine()", p.ParentScript);
        Assert.Contains("{$asm}", p.ParentScript);
    }

    [Fact]
    public void Build_HasNo_AdjacentSingleQuotes_LuaSyntaxTrap()
    {
        // See BootstrapAaScriptGeneratorTests for the full story.
        // Bug shape: `word''word` (apostrophe pair inside what was
        // meant to be one string). Bare `''` is a legitimate empty
        // Lua string in some contexts; the regex below threads the
        // needle.
        const string bugPattern = @"\w''\w";
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(field: new AddressLookupField
        {
            Name = "HP", Type = "System.Int32", Offset = 0x10, Size = 4,
        }));
        Assert.DoesNotMatch(bugPattern, p.ParentScript);
        foreach (var child in p.ChildRecords)
        {
            Assert.DoesNotMatch(bugPattern, child.Description);
            Assert.DoesNotMatch(bugPattern, child.Address);
        }
    }

    [Theory]
    [InlineData(8, 0x14)]
    [InlineData(4, 0x0C)]
    public void Build_SystemStringField_DereferencesToFirstCharInCeOffsetOrder(
        int pointerSize, int expectedCharsOffset)
    {
        // Managed System.String fields hold a pointer to the String object,
        // not inline UTF-16 bytes. CE .CT / Offset[0..n-1] order puts the final
        // offset (_firstChar = 2*ptr + 4) at index 0 and the field offset at
        // index 1 so CE evaluates [[symbol] + f.Offset] + charsOffset.
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(
            field: new AddressLookupField
            {
                Name   = "playerName",
                Type   = "System.String",
                Offset = 0x28,
                Size   = pointerSize,
            },
            pointerSize: pointerSize));

        var child = Assert.Single(p.ChildRecords);
        Assert.Equal(CeValueType.UnicodeString, child.ValueType);
        Assert.False(child.IsSigned);
        Assert.Equal(new[] { expectedCharsOffset, 0x28 }, child.Offsets);
    }

    [Fact]
    public void Build_SystemStringNearestField_AlsoDereferencesToFirstChar()
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(
            nearest: new AddressLookupField
            {
                Name   = "label",
                Type   = "System.String",
                Offset = 0x18,
                Size   = 4,
            },
            pointerSize: 4));

        var child = Assert.Single(p.ChildRecords);
        Assert.Equal(CeValueType.UnicodeString, child.ValueType);
        Assert.Contains("[closest below]", child.Description);
        Assert.Equal(new[] { 0x0C, 0x18 }, child.Offsets);
    }

    [Theory]
    [InlineData("System.IntPtr",  4, CeValueType.Dword)]
    [InlineData("System.UIntPtr", 4, CeValueType.Dword)]
    [InlineData("MyNs.MyClass",   4, CeValueType.Dword)]
    [InlineData("System.IntPtr",  8, CeValueType.Qword)]
    [InlineData("System.UIntPtr", 8, CeValueType.Qword)]
    [InlineData("MyNs.MyClass",   8, CeValueType.Qword)]
    public void Build_PointerSizedTypes_RespectPointerSize(
        string clrType, int pointerSize, CeValueType expected)
    {
        // x86 targets must map IntPtr/UIntPtr/reference fallback
        // to 4-byte Dword instead of 8-byte Qword.
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(
            field: new AddressLookupField
            {
                Name   = "ptrField",
                Type   = clrType,
                Offset = 0x20,
                Size   = pointerSize,
            },
            pointerSize: pointerSize));

        var child = Assert.Single(p.ChildRecords);
        Assert.Equal(expected, child.ValueType);
        Assert.Equal(new[] { 0x20 }, child.Offsets);
    }

    // ---- The record is no wider than the field ---------------------------

    [Theory]
    [InlineData("UnityEngine.LayerMask", 4, CeValueType.Dword, null)]
    [InlineData("Game.Flag", 1, CeValueType.Byte, null)]
    [InlineData("Game.Pair", 2, CeValueType.Word, null)]
    [InlineData("Game.Three", 3, CeValueType.Word, 3)]
    [InlineData("Game.Packed", 5, CeValueType.Dword, 5)]
    [InlineData("System.Int128", 16, CeValueType.Qword, 16)]
    [InlineData("System.Decimal", 16, CeValueType.Qword, 16)]
    [InlineData("Game.Unknown", 0, CeValueType.Byte, null)]
    [InlineData("System.Single", 4, CeValueType.Single, null)]
    public void Build_InlineValue_IsAsWideAsTheField_InEveryOutput(string type, int size, CeValueType scalar, int? bytes)
    {
        foreach (int ptr in new[] { 8, 4 })
        {
            var p = AddressLookupAaScriptGenerator.Build(BasicReq(field: new AddressLookupField
            {
                Name = "v", Type = type, Offset = 0x20, Size = size, IsValueType = true,
            }, pointerSize: ptr));

            AaScriptChildRecord child = Assert.Single(p.ChildRecords);
            Assert.Equal(scalar, child.ValueType);       // CreateAAScriptWithRecords: no length there
            Assert.Equal(bytes, child.ByteLength);
            Assert.Equal(bytes is not null, p.PrefersRecordTree);
            Assert.False(p.NeedsRecordTree);

            CeRecordNode node = p.ToRecordTree()[1];
            Assert.Equal(bytes, node.ByteLength);
            XElement xml = XDocument.Parse(p.ToCeXml()).Descendants("CheatEntries").Last().Element("CheatEntry")!;
            Assert.Equal(node.Type, (string?)xml.Element("VariableType"));
            Assert.Equal(bytes?.ToString(), (string?)xml.Element("ByteLength"));
            if (bytes is null) continue;
            Assert.Equal("Array of byte", node.Type);
            Assert.NotEqual("Array of byte", node.ScalarType);
        }
    }

    [Theory]
    [InlineData(1, CeValueType.Byte)]
    [InlineData(4, CeValueType.Dword)]
    [InlineData(8, CeValueType.Qword)]
    [InlineData(0, CeValueType.Byte)]
    public void Build_EnumOfUnknownUnderlyingType_UsesTheSize(int size, CeValueType expected)
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(field: new AddressLookupField
        {
            Name = "e", Type = "Game.Kind", Offset = 0x20, Size = size, IsEnum = true, IsValueType = true,
        }));
        Assert.Equal(expected, Assert.Single(p.ChildRecords).ValueType);
        Assert.False(p.PrefersRecordTree);
    }

    [Fact]
    public void ToCeXml_EscapesWhatXmlForbids()
    {
        var p = AddressLookupAaScriptGenerator.Build(BasicReq(className: "Obf<\u0001\uFFFE>", field: new AddressLookupField
        {
            Name = "a\u0002&\uD800", Type = "System.Int32", Offset = 0x10, Size = 4,
        }));
        string xml = p.ToCeXml();
        XDocument doc = XDocument.Parse(xml);
        Assert.Contains("\\u0001", xml);
        Assert.Contains("a\\u0002&amp;\\uD800", xml);
        Assert.NotNull(doc.Root);
    }
}
