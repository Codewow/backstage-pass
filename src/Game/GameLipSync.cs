using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using BackstagePass.Charts;
using LipSyncData = RebirthCommon.Parsing.LipSyncData;
using LipSyncViseme = RebirthCommon.Parsing.LipSyncViseme;

namespace BackstagePass.Game;

/// <summary>
/// Builds the game's <c>LipSyncData</c> (a List&lt;LipSyncViseme&gt;) from generated keys. LipSyncViseme holds a
/// Nullable&lt;Viseme&gt;, which interop can't marshal, so the list's backing array is written raw:
///   { long Position; Nullable&lt;Viseme&gt; { bool hasValue; int value }; float Weight; string OriginalWord }.
/// Every offset is read from the runtime's field info and checked before anything is written.
/// </summary>
internal static unsafe class GameLipSync
{
    static int _elemSize = -1, _offPos, _offHas, _offVal, _offWeight, _offWord, _offItems, _offSize;

    public static LipSyncData Build(List<LipSyncKey> keys)
    {
        if (keys.Count == 0) throw new ArgumentException("no keys");
        var list = new Il2CppSystem.Collections.Generic.List<LipSyncViseme>();   // also initialises the class pointers
        if (_elemSize < 0) ResolveLayout();
        list.Capacity = keys.Count;
        byte* obj = (byte*)list.Pointer;
        IntPtr items = *(IntPtr*)(obj + _offItems);
        if (items == IntPtr.Zero || *(long*)((byte*)items + 0x18) < keys.Count) throw new InvalidOperationException("viseme array not allocated");
        byte* data = (byte*)items + 0x20;
        new Span<byte>(data, keys.Count * _elemSize).Clear();
        for (int i = 0; i < keys.Count; i++)
        {
            byte* e = data + (long)i * _elemSize;
            *(long*)(e + _offPos) = keys[i].Us;
            if (keys[i].Viseme is int v) { e[_offHas] = 1; *(int*)(e + _offVal) = v; }
            *(float*)(e + _offWeight) = keys[i].Weight;
            // OriginalWord stays null (not used for animation; avoids GC write barriers into the array)
        }
        *(int*)(obj + _offSize) = keys.Count;
        if (list.Count != keys.Count) throw new InvalidOperationException("viseme list count did not stick");
        return new LipSyncData { Visemes = list };
    }

    static int FieldOffset(Type t, string name)
    {
        var f = AccessTools.Field(t, "NativeFieldInfoPtr_" + name) ?? throw new MissingFieldException(t.Name, name);
        return (int)IL2CPP.il2cpp_field_get_offset((IntPtr)f.GetValue(null));
    }

    static void ResolveLayout()
    {
        const int Header = 0x10;   // value-type field offsets are reported as if boxed
        var vt = typeof(LipSyncViseme);
        int pos = FieldOffset(vt, "_Position_k__BackingField") - Header;
        int vis = FieldOffset(vt, "_Viseme_k__BackingField") - Header;
        int weight = FieldOffset(vt, "_Weight_k__BackingField") - Header;
        int word = FieldOffset(vt, "_OriginalWord_k__BackingField") - Header;
        uint align = 0;
        int size = IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<LipSyncViseme>.NativeClassPtr, ref align);

        // Nullable<Viseme>: take its class from the field's type
        var visField = (IntPtr)AccessTools.Field(vt, "NativeFieldInfoPtr__Viseme_k__BackingField").GetValue(null);
        var nullable = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(visField));
        int has = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.il2cpp_class_get_field_from_name(nullable, "hasValue")) - Header;
        int val = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.il2cpp_class_get_field_from_name(nullable, "value")) - Header;

        var listClass = Il2CppClassPointerStore<Il2CppSystem.Collections.Generic.List<LipSyncViseme>>.NativeClassPtr;
        int itemsOff = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.il2cpp_class_get_field_from_name(listClass, "_items"));
        int sizeOff = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.il2cpp_class_get_field_from_name(listClass, "_size"));

        // Expected (decompiled): 0x20-byte element, Position 0, Viseme 8 (hasValue 0, value 4), Weight 0x10, word 0x18.
        if (size != 0x20 || pos != 0 || vis != 8 || weight != 0x10 || word != 0x18 || has != 0 || val != 4 || itemsOff < 0x10 || sizeOff < 0x10)
            throw new InvalidOperationException($"unexpected LipSyncViseme layout (size {size}, pos {pos}, viseme {vis}+{has}/{val}, weight {weight}, word {word}, list {itemsOff}/{sizeOff})");
        _offPos = pos; _offHas = vis + has; _offVal = vis + val; _offWeight = weight; _offWord = word;
        _offItems = itemsOff; _offSize = sizeOff; _elemSize = size;
    }
}
