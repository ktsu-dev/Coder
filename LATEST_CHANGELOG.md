## v3.21.0 (minor)

Changes since v3.20.0:

- Filter parameter names before adding them to the local-name scope (Claude)
- Escape a parameter or local named after the receiver at every use (Claude)
- [patch] Spell a non-public Go property's invented accessors unexported (Claude)
- Say the declared type of an inferred local with no initialiser in C++ and Rust [patch] (Claude)
- Map ValueInitialisableFieldTypes' members with Select (Claude)
- Derive Default where a Rust constructor value-initialises a field [patch] (Claude)
- Refuse a YAML entry that holds two nodes instead of keeping one (Claude)
- Parenthesise enum sibling references in Rust and negative values in JavaScript [patch] (Claude)
- Make a string constant read as a String into one in Rust [patch] (Claude)
- Address SonarCloud findings on the setter clash fix (Claude)
- [patch] Keep a property's setter clear of a user method of its name (Claude)
- Write an inferred string-literal local as std::string and String [patch] (Claude)
- Align Go fields and constants only within runs gofmt aligns [patch] (Claude)
- Refuse to copy the generator's error message as generated code [patch] (Claude)
- [patch] Move to ImGui.App 4.0.0 and drop Silk.NET (Claude)
- Escape a keyword-named interface method in C's vtable struct [patch] (Claude)
- Reference ktsu.UndoRedo instead of ktsu.UndoRedo.Core [patch] (matt-edmondson)
- Merge main into dependabot/nuget/ktsu-d432dab231 (matt-edmondson)
- Remove casts that MSTest 4.5.3 makes redundant [patch] (matt-edmondson)

