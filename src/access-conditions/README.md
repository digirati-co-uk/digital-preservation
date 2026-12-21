# Access conditions: from choices to METS

`access_conditions.py` shows how a Protected Access Level and a Copyright Statement become the
`mods:accessCondition` elements the platform writes, using the access condition profile
(`leeds.json`). It's the same logic as the Preservation API's (#433), kept as short as possible so
that it can be read and re-implemented elsewhere, for example in Goobi. It needs Python 3.8 or later
and no packages.

```
python access_conditions.py PA1 inc-low-risk
```
```xml
<mods:accessCondition type="restriction on access">PA1</mods:accessCondition>
<mods:accessCondition type="copyright statement">inc-low-risk</mods:accessCondition>
<mods:accessCondition type="use and reproduction">http://rightsstatements.org/vocab/InC/1.0/</mods:accessCondition>
<mods:accessCondition type="tier">1</mods:accessCondition>
```

- `--list` lists the values you can choose.
- `--table` prints every combination, tab-separated, to check a port against.
- `--profile <file>` reads another profile. By default it reads `leeds.json` from beside the script,
  or else from `src/DigitalPreservation/Preservation.API/AccessConditionProfiles/`. To hand the script
  to someone, send `leeds.json` with it. The profile must be plain JSON: the annotated `leeds.jsonc`
  won't load, because of its comments.

The script's docstring says what it leaves out: inheritance between divs, the IIIF public text, and
several restriction levels on one div.
The profile itself is described in
[docs/internals/access-condition-profile.md](../../docs/internals/access-condition-profile.md).
