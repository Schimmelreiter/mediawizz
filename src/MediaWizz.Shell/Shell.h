#pragma once
#include <windows.h>
#include <propsys.h>

// {8B7E57CF-B03E-4917-AD1B-B2045F0C11D4} - also in ShellColumn.cs, which does the registration
static const CLSID CLSID_MediaWizzProperties = {
    0x8b7e57cf, 0xb03e, 0x4917, {0xad, 0x1b, 0xb2, 0x04, 0x5f, 0x0c, 0x11, 0xd4}};

// System.Keywords, "Tags" or "Markierungen" in Explorer
static const PROPERTYKEY PKEY_Tags = {
    {0xF29F85E0, 0x4FF9, 0x1068, {0xAB, 0x91, 0x08, 0x00, 0x2B, 0x27, 0xB3, 0xD9}}, 5};

inline bool SameKey(const PROPERTYKEY& a, const PROPERTYKEY& b) {
    return a.pid == b.pid && IsEqualGUID(a.fmtid, b.fmtid);
}

extern LONG g_references;

HRESULT CreatePropertyHandler(REFIID riid, void** object);
