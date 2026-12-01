# NavigationInclude analyzer: how it works

This document explains how the NavigationInclude analyzer is built. It is for developers who want to understand
or change it. You do not need to know Roslyn: the few compiler words it uses are explained where they appear.

If you only want to *use* the analyzer, read the [package README](../../README.md#navigation-include-analyzer).

## Contents

1. [Why this analyzer exists](#why-this-analyzer-exists)
2. [What the analyzer checks](#what-the-analyzer-checks)
3. [Limitations](#limitations)
4. [How it works: one idea, two jobs](#how-it-works-one-idea-two-jobs)
5. [Two examples, step by step](#two-examples-step-by-step)
6. [Bridging](#bridging)
7. [Reading the code: bodies and positions](#reading-the-code-bodies-and-positions)
8. [Special cases](#special-cases)
9. [When the analyzer cannot read the code](#when-the-analyzer-cannot-read-the-code)
10. [Files](#files)

## Why this analyzer exists

In Entity Framework Core, a *navigation property* (for example `user.Profile`) is **not loaded by default**.
It is filled only if the query asks for it with `Include`:

```csharp
var user = await db.Users.FirstAsync(u => u.Id == id);                               // Profile is null
var user = await db.Users.Include(u => u.Profile).FirstAsync(u => u.Id == id);       // Profile is loaded
```

If the code reads `user.Profile.Timezone` and `Include` was forgotten, the program fails at run time with a
`NullReferenceException`. The compiler does not warn about it. This is hard to find, because:

- the query and the code that uses `user.Profile` are often in different methods, or even different classes;
- the code works in tests if the test data happens to have a profile, or if the entity is already in the EF cache;
- somebody can remove an `Include` later and nothing shows that another method needed it.

The analyzer moves this check from run time to compile time. A developer writes the requirement **in the method
that needs the property**, and the analyzer checks **every place that calls the method**:

```csharp
[IncludeRequired(nameof(user), nameof(User.Profile))]   // "who calls me must load Profile"
void UpdateProfile(User user, string timezone)
    => user.Profile.Timezone = timezone;

async Task Handle(int id)
{
    var user = await db.Users.Include(u => u.Profile).FirstAsync(u => u.Id == id);
    UpdateProfile(user, "UTC");          // OK: Profile is loaded
}

async Task HandleBroken(int id)
{
    var user = await db.Users.FirstAsync(u => u.Id == id);
    UpdateProfile(user, "UTC");          // warning: Profile is not loaded
}
```

This is the example used in the rest of this document.

## What the analyzer checks

Three kinds of places, and all of them ask the same thing about one value:

| Place | What is checked |
|---|---|
| a read of a `[TrackIncludeRequired]` property, `x.Profile` | the value in front of it, `x`, must have `Profile` loaded |
| a call of a method with `[IncludeRequired(param, path)]` | the argument for `param` must have `path` loaded |
| a `return` in a method with `[Includes(path)]` | the returned value must have `path` loaded (not checked if `Verify = false`) |

The rule does not depend on the place but on where the search ended, which the answer says:

| Answer | Rule | Meaning |
|---|---|---|
| `Loaded` | none | |
| `NotRequiredBy(parameter, path)` | INCL001 | the entities came from a parameter of a method that does not ask for the path; the message names that parameter and the path counted from it |
| `NotLoaded(path)` | INCL002 | they came from a query without the `Include`, or a method of this project that does not promise it; the message names the path to load there |
| `Unknown(value)` | INCL004 | the search could not read `value` |

A `return` reports INCL003 instead of INCL001 or INCL002, because the method itself promised the path.

`IncludeFlowHandler` walks each statement's operations once and sends a property read to `TryCheckRead`, a call
to `TryCheckCall` and the statement itself to `TryCheckReturn`. Each starts with the cases it skips, then asks the
search, then turns the answer into a diagnostic.

Three more results come out of the search itself. **INCL004** means *the analyzer could not read the code far
enough to decide*; it is a warning with a code fix, see
[When the analyzer cannot read the code](#when-the-analyzer-cannot-read-the-code). **INCL005** and **INCL006**
are about the bridges themselves: one names a member that does not exist, the other describes a method the
rules do not allow, see [Bridging](#bridging).

## Limitations

The analyzer reads one method body at a time and trusts its attributes. What follows is what it cannot see, and
what it answers instead. `Unknown` is reported as INCL004; the other answers are silent or a real warning.

**Ways of loading it does not know.** Only `Include`, `ThenInclude`, `[Includes]` and `[IncludeRequired]` count as
loading a property.

| Not recognized | Result |
|---|---|
| explicit loading, `db.Entry(user).Reference(u => u.Profile).LoadAsync()` | false INCL002 |
| lazy loading proxies, `AutoInclude()` in the model, entities already tracked by the context | false INCL002 |

**Values it cannot follow.** The search stops with `Unknown`:

| Value | Example |
|---|---|
| a call into another assembly that nothing annotates | `query.Paginate(1)` from a library without `[assembly: PassesIncludes]` |
| a property of a library type | `page.Items`; an attribute cannot describe a property |
| a field, a static property, `this` | `_cachedUser`, `Current.User` |
| a lambda parameter nothing annotates | the `i` of `Select((u, i) => ...)`, a lambda given to a method outside LINQ |
| an `out` argument of a method nothing annotates | `Compute(out var user)` |
| a type change | `Cast<T>()`, `OfType<T>()` |
| unreachable code | no block jumps there |

**Promises it does not check.**

- `[PassesIncludes]` is believed as written. A wrong one silences real warnings; INCL006 only rejects the
  shapes that are easy to get wrong (an instance method, a changed entity type).
- `[Includes(..., Verify = false)]` is believed without reading the method body.
- A method of this project with no attribute is read as promising nothing, so its result is `NotLoaded`, even if
  its body does load the property.

**Deliberately optimistic.**

- `new User()`, `new User { … }` and `user with { … }` count as loaded: the object is created here, so there was no
  query to miss. Assigning a property loads it and everything under it, whatever the value is; see
  [Re-initialization](#re-initialization).
- Reads inside an expression tree, `query.Where(u => u.Profile.IsActive)`, are not checked, because EF translates
  them to SQL.
- Only properties marked `[TrackIncludeRequired]` are checked at all.

## How it works: one idea, two jobs

### The idea

At each checked place the analyzer asks:

> **Is the property loaded in this value, at this point of the code?**

A value does not say by itself whether its property is loaded, so the analyzer does what a person does when
reading code: it goes **backward**, to the place where the value was made.

```csharp
var user = await db.Users.Include(u => u.Profile).FirstAsync();
user = await db.Users.FirstAsync();          // ② the last write has no Include → not loaded
UpdateUserProfile(user, dto);                // ① start here, look up for "user = ..."
```

Sometimes several paths lead to the same place, for example after an `if`. Then the property must be loaded on
**every** path. The paths come from Roslyn's *control flow graph* — its picture of a method as blocks of
statements connected by arrows — so the analyzer needs no special code for `if`, `switch`, `?:`, `??`, loops,
`try` or `foreach`.

### The five words the code is built from

| Word | Meaning | File |
|---|---|---|
| **Value** | a place where entities sit: a variable, a parameter, an argument or the result of an expression, together with the position in the code where it is read | `Search/Value.cs` |
| **Answer** | what the search decided, one type per kind: `Loaded`, `NotLoaded(path)`, `NotRequiredBy(parameter, path)` or `Unknown(value)`. Created through the static members of `Answer` and matched by type | `Search/Answer.cs` |
| **Path** | the navigation path asked for, such as `Settings.Profile`. It grows at the front while the search walks back over navigation reads. Inside an `Include(...).ThenInclude(...)` chain it also holds a cursor: how many segments at its end the ThenIncludes have matched | `Requirements/NavigationPath.cs` |
| **Write** | one thing found above a variable: `Written`, `MemberWritten`, `OutArgument`, `MethodParameter`, `LambdaParameter`, `NothingNew`, `NeverWritten`, `Unreadable` | `Search/Write.cs` |
| **Bridge** | an annotated move from one value to another that keeps the same entities: `Where`, `ToList`, an indexer. A pair of `BridgeEnd`s, read backwards | `Bridging/Bridge.cs` |

A value is a question and an answer is a decision, and the code never mixes the two. A write is a fact about the
code and never a decision.

### The two jobs

The search itself is one function, `IncludeSearcher.Check(value, path, position)`, and two classes share the
work behind it:

| Class | Its question | What it knows | What it never does |
|---|---|---|---|
| `IncludeSearcher` | does this value have the include? | `Include`, bridges, the three answers | read blocks or statements |
| `WritesWalker` | where was this variable written? | statements, blocks, `if`, loops, `try`, lambdas | decide anything |

The walker reports writes, `IncludeSearcher` says what they mean, and only `IncludeSearcher` calls the walker,
never the other way round. Only the walker needs memory: it remembers the blocks it has already read, which is
what stops a loop from walking forever. It remembers them per variable and per path, because two branches can
read the same variable for different paths, as in `flag ? user : user.Manager`.

The whole search is these two jobs calling each other back:

```text
Check(value):
    IncludeSearcher reads the value
        it was made from another value  → start again with that one
        it is a variable                → ask the walker where it was written
                                          the walker reports one write per path
                                          IncludeSearcher reads each write, and gets
                                          an answer or a new value to start again with
        anything else                   → an answer

    every path must end at Loaded
```

### What IncludeSearcher does

It has two questions: what a value is, and what a write of the walker means. Both end at an answer, or at a
new value to start again with. The tables under the diagrams say which code each label stands for.

```mermaid
flowchart TD
    VALUE{"What is this value?"}
    SOURCE["its source<br/>→ start again with it"]
    WRITES["ask the walker,<br/>then read every write"]
    MEANS{"What does this write mean?"}
    LOADED(["Loaded"])
    NOTLOADED(["NotLoaded(path)"])
    NOTREQUIRED(["NotRequiredBy(parameter, path)"])
    UNKNOWN(["Unknown(value)"])
    INSTANCE["the entity in front<br/>→ start again, segment in front of the path"]

    VALUE -->|"an Include covering the path"| LOADED
    VALUE -->|"an annotated member"| SOURCE
    VALUE -->|"new User()"| LOADED
    VALUE -->|"db.Users"| NOTLOADED
    VALUE -->|"undeclared, our code"| NOTLOADED
    VALUE -->|"undeclared, a library"| UNKNOWN
    VALUE -->|"a navigation read, user.Settings"| INSTANCE
    VALUE -->|"a variable"| WRITES

    WRITES --> MEANS
    MEANS -->|"NothingNew<br/>a required parameter"| LOADED
    MEANS -->|"Written<br/>OutArgument<br/>LambdaParameter"| SOURCE
    MEANS -->|"MemberWritten"| SPLIT["the start before the assignment<br/>and the rest in the assigned value"]
    SPLIT --> WRITES
    SPLIT --> SOURCE
    MEANS -->|"a plain parameter"| NOTREQUIRED
    MEANS -->|"NeverWritten"| NOTLOADED
    MEANS -->|"Unreadable"| UNKNOWN

    INSTANCE --> VALUE

    SOURCE --> VALUE
```

### How the walker finds the writes

It only reads code. Every arrow that ends in a box is a write it reports, and `IncludeSearcher` is the one that
says what the write means. "Read every way in" means every block that jumps here, and for a `catch` or a
`finally` every place inside the `try` as well.

```mermaid
flowchart TD
    BLOCK{"Is there a write above,<br/>in this block?"}
    WAYSIN{"How can the code<br/>enter this block?"}
    BODY{"Whose body is it?"}

    BLOCK -->|"user = expr"| WRITTEN["Written"]
    BLOCK -->|"f(out var user)"| OUT["OutArgument"]
    BLOCK -->|"user.Settings = expr<br/>for Settings.Profile"| MEMBER["MemberWritten"]
    BLOCK -->|"nothing here"| WAYSIN

    WAYSIN -->|"read every way in"| BLOCK
    WAYSIN -->|"a loop came back"| NOTHING["NothingNew"]
    WAYSIN -->|"no way in"| UNREADABLE["Unreadable"]
    WAYSIN -->|"the body starts"| BODY

    BODY -->|"a method parameter"| PARAMETER["MethodParameter"]
    BODY -->|"a lambda parameter"| LAMBDA["LambdaParameter"]
    BODY -->|"captured: read outside"| BLOCK
    BODY -->|"nothing wrote it"| NEVER["NeverWritten"]
```

Two rules are in neither diagram:

1. When a step gives **several** values (the two ways into a block after an `if`, or two sources of one call),
   **every one** of them must end at `Loaded`. The first one that does not gives the answer.
2. A dead end is never "nothing". It is always `NotLoaded`, `NotRequiredBy` or `Unknown`, so a path that leads nowhere cannot
   silently disappear from the check.

### Where each path ends

| Ending | Answer | Example |
|---|---|---|
| an `Include()` chain covering the path | `Loaded` | `db.Users.Include(u => u.Settings).ThenInclude(s => s.Profile)` for `Settings.Profile` |
| a method that promises it | `Loaded` | `[Includes("Profile")] Task<User> GetUser()` |
| a parameter the method requires loaded | `Loaded` | `[IncludeRequired(nameof(user), "Profile")] void Update(User user)` |
| a freshly constructed object | `Loaded` | `new User()` — it was not sourced from a query, so there was no Include to miss |
| a loop that came back to a block already read | `Loaded` | this path adds nothing new |
| a query the search read to its start | `NotLoaded(path)` | `db.Users` with no `Include` |
| a method of this project that promises nothing | `NotLoaded(path)` | it can be read, and it says nothing |
| a method parameter without the attribute | `NotRequiredBy(parameter, path)` | reported as INCL001, which asks for `[IncludeRequired]` |
| a member nothing annotates, in another assembly | `Unknown` | `query.Paginate(1)` from a library |
| a lambda parameter nothing annotates | `Unknown` | the `i` of `Select((u, i) => …)`, a lambda given to a method outside LINQ |
| an `out` argument of a method nothing annotates | `Unknown` | `Compute(out var user)`, while `d.TryGetValue(k, out var user)` follows `d` |
| unreachable code | `Unknown` | no block jumps there |

`NotLoaded` and `NotRequiredBy` are mistakes in the user's code and `Unknown` is a limit of the analyzer. They
must not be mixed, because a wrong warning is worse than no warning. The path an ending carries is counted from
that ending, which is where the fix goes: `NotLoaded(Settings.Profile)` at `db.Users` means the query must load
`Settings.Profile`, even if the read that started the search was `user.Settings.Profile`.

### Nested paths

The search asks for a path, not a single property. A navigation read on the way back puts its property in
front of it:

```text
user.Settings.Profile          a read of Profile → Value( user.Settings ), path "Profile"
Value( user.Settings )         a navigation read → Value( user ), path "Settings.Profile"
```

A `Select(u => u.Settings)` bridge does the same with the selector's member chain, and every ending compares the
whole path: an `Include(...).ThenInclude(...)` chain, `[Includes]` and `[IncludeRequired]` cover it when their own
path starts with it, so `Settings.Profile` covers `Settings`.

Every read of a tracked property is its own check. `user.Settings.Profile` asks for `Settings` and for
`Settings.Profile` on `user`, and each read that is not covered is reported on its own name.

### What the walker reports

Every case of `Write`, which is the walker's whole vocabulary. It never decides anything; the right column is
what `IncludeSearcher` makes of each one.

| Write | Found where | What the search does |
|---|---|---|
| `Written(value)` | `user = expr`, `var user = expr`, `var (id, user) = pair` | read that value |
| `MemberWritten` | `user.Settings = expr` or `user.Settings.Profile = expr` when the path starts with the assigned properties | search the start in front of the last assigned property above the assignment, and the rest of the path in the assigned value |
| `OutArgument(call, parameter)` | `d.TryGetValue(key, out var user)` | cross the bridge out of that parameter |
| `MethodParameter(parameter)` | the start of a method body | `Loaded` if the method requires the path, else `NotRequiredBy(parameter, path)` |
| `LambdaParameter(parameter, …)` | the start of a lambda body | cross the bridge out of that parameter |
| `NothingNew` | a block the walk has already read | `Loaded` — this path adds nothing |
| `NeverWritten` | the start of a body, with no write anywhere above | `NotLoaded(path)` |
| `Unreadable` | a body the walker cannot read, or an assignment that reaches the path through another name (see [Another name for the path](#another-name-for-the-path)) | `Unknown` |
| nothing at all | a statement that does not write the variable | keep reading upward |

An assignment of a property splits the path where it ends, and both parts are searched backward like any
other value. For `Settings.Profile` of `user`:

| Assignment | In front of it, above the assignment | In the assigned value |
|---|---|---|
| `user.Settings = expr` | nothing | `Profile` of `expr`, so `new UserSettings()` is `Loaded` and `other.Settings` asks `other` |
| `user.Settings.Profile = expr` | `Settings` of `user` | nothing: the property itself was set |
| `user.Profile = expr`, `user.Settings.Other = expr` | — | — the walk keeps reading upward |

`new User { Settings = expr }` is the same assignment on the compiler's temporary. When the right side spans
several statements, the compiler captures the target first (`#1 = user.Profile; …; #1 = #2`). The walker reads
that capture backward like any other variable, so it finds `user.Profile` above the assignment.

A "variable" here is a local, a parameter or a temporary the compiler made (`#1`), see
[Special cases](#special-cases).

## Two examples, step by step

### Example 1: a straight line

```csharp
var user = await db.Users.Include(u => u.Profile).FirstAsync(u => u.Id == id);
UpdateProfile(user, "UTC");          // ← the analyzer checks this argument
```

```text
Value( user , before "UpdateProfile(user, …)" )
      a variable → the walker reports the write "var user = await …"
Value( db.Users.Include(u => u.Profile).FirstAsync(…) , before "var user = …" )
      "await" is removed when the value is created
      FirstAsync has a bridge: it hands back the entities it was called on → look at the source
Value( db.Users.Include(u => u.Profile) , before "var user = …" )
      Include names Profile
Answer.Loaded                                    → nothing is reported
```

Without the `Include`, the last two steps become `Value( db.Users , … )` → `NotLoaded`, and the analyzer reports
INCL002.

### Example 2: a branch

Here the search must check two paths, and they give different answers:

```csharp
1   var query = db.Users.AsQueryable();
2   if (withProfile)
3   {
4       query = query.Include(u => u.Profile);
5   }
6
7   var user = await query.FirstAsync();
8   UpdateProfile(user, "UTC");        // [IncludeRequired(nameof(user), "Profile")]
```

```text
① Value( user , before line 8 )
     a variable → the walker reads the block upward → line 7 writes it

② Value( query.FirstAsync() , before line 7 )     "await" is removed
     FirstAsync hands back the same entities → look at the source

③ Value( query , before line 7 )
     a variable again → nothing above line 7 in this block
     → the walker reports one write per way into the block, and BOTH must end at Loaded:

     ├─ way A — from the end of the "if" body
     │  ④ Value( query.Include(u => u.Profile) , before line 4 )
     │  ⑤ Answer.Loaded                                                          ✓
     │
     └─ way B — from the block before the "if"
        ⑥ Value( db.Users.AsQueryable() , before line 1 )
             AsQueryable hands back the same entities → look at the source
        ⑦ Value( db.Users , before line 1 )
             a DbSet property — no bridge describes it
        ⑧ Answer.NotLoaded                                                       ✗

Every way must be Loaded → the answer is not Loaded → INCL002 on line 8
```

A value has two parts, and the two jobs change them differently:

- **②→③ and ⑥→⑦ change only the value.** The position stays the same, because one call is removed from the
  chain. This is `IncludeSearcher` reading an expression.
- **①→②, ③→④ and ③→⑥ also change the position.** The search moves to another statement, another block or out of
  a lambda. This happens only for a variable, and it is the `WritesWalker`.

### Example 3: a value made of many steps

One value can be a whole chain. Here every kind of step appears once:

```csharp
1   var page = await db.Users.Include(u => u.Profile).Paginate(1);
2   foreach (var user in page)
3   {
4       UpdateProfile(user, "UTC");     // [IncludeRequired(nameof(user), "Profile")]
5   }
```

`Paginate` is a library method, annotated once for the solution, and its `PagedResult<T>` implements
`IEnumerable<T>`:

```csharp
[assembly: PassesIncludes(typeof(SomeLib.QueryExtensions), "Paginate", "query")]
```

```text
① Value( user , before line 4 )
     a variable → the walker finds what "foreach" became: "user = #1.Current"

② Value( #1.Current , inside the loop )
     Current is annotated on IEnumerator<T> → look at the object it is read on

③ Value( #1 , inside the loop )
     a temporary, still a variable → the walker finds "#1 = page.GetEnumerator()"

④ Value( page.GetEnumerator() , before the loop )
     GetEnumerator is annotated on IEnumerable<T>, which PagedResult<T> implements
     → look at the object it is called on

⑤ Value( page , before the loop )
     a variable again → line 1 writes it

⑥ Value( db.Users.Include(u => u.Profile).Paginate(1) , before line 1 )
     "await" is removed; Paginate is annotated with the parameter "query"
     → look at the argument passed for that parameter, not at the result

⑦ Value( db.Users.Include(u => u.Profile) , before line 1 )
⑧ Answer.Loaded                                                              ✓
```

Steps ②, ④ and ⑥ cross bridges, ①, ③ and ⑤ are the walker, and nothing in this chain needed a rule of its
own: `foreach`, the enumerator and the library method are all bridges.

Only one of those bridges was written by hand. `Current` and `GetEnumerator` are built in, and they carry the
whole `foreach`.

Had `PagedResult<T>` not been enumerable — `foreach (var user in page.Items)` over a plain class — the search
would stop at `page.Items` with INCL004, and **there would be nothing to write**: an annotation can only
describe a method, so a library that hands its entities back through a property cannot be followed. The fix is
on the type, not on an attribute: make it implement `IEnumerable<T>`.

## Bridging

The search walks backwards through a method body and never reads another method. At every call it therefore
has to be told whether the entities coming out are the ones that went in, and where they went in from.

Bridging is how it is told. The goal is that crossing a call is a **lookup in data**, never logic in the
search: one table of facts about members, one vocabulary they are written in, and a search that can cross a
member it has never heard of as long as something describes it. Adding support for a library is then a line,
not a code change.

A **bridge** is a pair of ends attached to a member:

```csharp
Bridge(BridgeEnd From, BridgeEnd To)
```

`From` is where the search is standing, `To` is where it goes next. The pair reads backwards because the
search does. Crossing it means: look up the member, read `To`, find that value in the call, continue there.

A bridge carries no property name. It states only that the entities at both ends are the **same objects**,
which is why one bridge covers every navigation property. A member with no bridge is not crossed — nothing is
inferred from types or names, and the search has no special case for `System.Linq` or EF Core.

### The four moves

A call offers three places where entities can sit, so `BridgeEnd` has three cases:

| End | Means |
|---|---|
| `Result` | what the call handed back |
| `Instance` | what it was used on; for an extension method, its first parameter |
| `Parameter(name, lambdaPosition)` | something passed to it |

Only four pairs are meaningful. The search always stands on a result or on something that arrived through a
parameter, so `From` is never `Instance`; it only moves backwards, so `To` is never `Result`:

| From | To | Example | Moves to |
|---|---|---|---|
| `Result` | `Instance` | `users.ToList()`, `users[0]` | `users`, `page` |
| `Result` | `Parameter` | `Enumerable.ToList(users)` | `users` |
| `Parameter` | `Instance` | `dict.TryGetValue(id, out var user)` | `dict` |
| `Parameter` | `Parameter` | `Enumerable.Select(query, selector)` | `query` |

Both invariants are asserted in the `Bridge` constructor.

The shape of the move does not matter to the search — collection to collection, collection to one value, one
value to collection, one value to another are all the same thing.

### A chain, step by step

```csharp
var user = dbContext.Users.Include(u => u.Profile).Where(u => u.IsActive).ToList()[0];
```

A person reads the chain and never doubts that the `User` at the end is one of the users the query loaded.
The search stands on one value at a time, and nothing in a value says where it came from, so every step needs
a line:

| Standing on | Bridge | Line in `BuiltInBridges` |
|---|---|---|
| `list[0]`, a `User` | `Result -> Instance` on `IList<T>.this[]` | `Annotate(GenericIList, member: "this[]", from: Result, to: Instance)` |
| `....ToList()`, a `List<User>` | `Result -> Instance` on `Enumerable.ToList` | `Annotate(LinqEnumerable, member: "ToList", from: Result, to: Instance)` |
| `....Where(...)`, an `IEnumerable<User>` | `Result -> Instance` on `Enumerable.Where` | `Annotate(LinqEnumerable, member: "Where", from: Result, to: Instance)` |
| `....Include(...)` | none — this is the answer | read by `EfIncludeReader` |

The three lines are identical, and the three `Instance` ends resolve differently. `BridgeCrosser` has one
branch per shape the search stands on: for a call it runs `GetCallSource`, where `RoslynReader.GetReceiver`
falls back to the first argument because `ToList` and `Where` are extension methods; for a property
reference it takes `reference.Instance` directly. Only the crosser knows the difference — the table and the
search do not.

Remove the `this[]` line and the search stops at `list[0]` with INCL004 — not because indexing is hard to
analyse, but because nothing would say that an element of a list is one of the things in the list.

### One end for three shapes

`Parameter` covers an ordinary argument, an `out` argument the call wrote, and a parameter of a callback the
call was given. The search only needs to know which parameter the entities travelled through, and a parameter
is never both an `out` and a callback, so the three cannot collide. `BuiltInBridges` still spells them
differently, so a reader sees which is which:

```csharp
Annotate(type,       member: "Select",      from: Callback("selector"),          to: Instance),
Annotate(type,       member: "Aggregate",   from: Callback("func", position: 1), to: Instance),
Annotate(Dictionary, member: "TryGetValue", from: OutArgument("value"),          to: Instance),
Annotate(type,       member: "Join",        from: Callback("innerKeySelector"),  to: Parameter("inner")),
```

### Why the lambda position is written down

A callback is handed values from more than one place, and their **types cannot tell them apart**:

| Lambda | Position 0 | Position 1 |
|---|---|---|
| `Select(u => ...)` | the element | — |
| `Select((u, i) => ...)` | the element | an index, not an entity |
| `GroupBy(k, (key, group) => ...)` | the key | the group |
| `Aggregate(seed, (acc, u) => ...)` | the accumulator, **same type as the element** | the element |
| `Join(..., (outer, inner) => ...)` | from the outer collection | from the inner one |

An earlier attempt replaced the position with a type comparison and fell over on `Aggregate` and self-joins,
where both parameters are the same type. The position is data, not something to infer. Nothing is inferred
from the delegate type either: a parameter nobody named is not followed, which is why the search stops at the
`i` of `Select((u, i) => ...)`.

### Built-in bridges

`BuiltInBridges.cs` holds the table, one line per member of `System.Linq`, EF Core and the collection types.
Each line means exactly what a `[PassesIncludes]` means and goes through the same lookup, so nothing about
Microsoft's methods is special.

Types are named by metadata string, so the analyzer does not depend on EF Core, and a line for a type the
project does not use simply matches nothing. A line on an interface covers every class implementing it, so
`IEnumerable<T>.GetEnumerator` covers the one `foreach` calls on a `List`, and `IList<T>` covers the indexer
of `List<T>`.

`Enumerable` and `Queryable` spell most operators identically, so those are written once in
`QueryOperators` and read for both. Keeping two hand-written copies in step is how `Queryable` once came to
claim a `ToDictionary` it does not have.

`Select` and `SelectMany` have no result line. They make new objects, so their result has no includes.

### Overloads that disagree

A line names a member, and a member can be several overloads that do different things:

```csharp
users.Min()                  // an element
users.Min(comparer)          // an element
users.Min(u => u.Manager)    // whatever the selector returned - which is also a User
```

Neither the parameter count nor the types can separate them, so the odd ones out are named:

```csharp
Annotate(type, member: "Min", from: Result, to: Instance, excludeOverloadsWithParameters: ["selector"]),
```

Six members need this: `Min`, `Max`, `ToDictionary` and their EF `Async` twins. Renaming a public BCL
parameter is source-breaking, because callers may pass by name, so the name is safe to lean on. What a name
cannot see is a future overload that projects under some other parameter name, which would silently widen the
line — the only place in the subsystem where a string failing to match makes the analyzer *more* permissive.

An entity-type comparison was tried here instead and does not work: `users.Min(u => u.Manager)` hands back a
`User` just as `users.Min()` does. See `CustomBridgeRules.EntityType`, which is why that code is nested out of
reach of the table.

### Custom bridges and their rules

Three places can annotate a member, and `Bridges.Find` asks them in order — the member itself has the last word,
then the built-in table, then an assembly attribute:

| Where | Example |
|---|---|
| on the member | `[PassesIncludes(nameof(query))] static PagedList<User> Paginate(this IQueryable<User> query, int page)` |
| on an assembly, the project or anything it references | `[assembly: PassesIncludes(typeof(SomeLib.Ext), "Paginate", "query")]` |
| built into the analyzer | `BuiltInBridges.cs` |

`PassesIncludesReader` turns the attribute into a `Bridge`, so the lookup and the rule that reports INCL006
cannot read it differently. An assembly attribute names the member by string and so speaks for every overload
at once; it therefore carries no overload data, and it is ignored for a property, which keeps every property
bridge one we can verify by reading it.

What somebody writes is a promise the analyzer cannot check, so `CustomBridgeRules` allows only the shapes
where it cannot quietly be false. Both are reported as **INCL006** and otherwise ignored:

| Rule | Why |
|---|---|
| the method must be **static** | an instance method can change what it was called on, or hand back something built from a field, and the annotation would still look right |
| the **entity type must not change** | otherwise nobody reading the code can say which query a value came from, which is the question the analyzer exists to answer |

The type check strips containers from both sides — `Task`, `Nullable`, arrays, anything enumerable, with
dictionaries and groupings holding their entities in the last argument — and the leaves must match. A
container of somebody's own is not on that list, so a bridge into one is rejected: it looks the same as a
bridge to an unrelated entity, and making it implement `IEnumerable<T>` is what tells the two apart. A type
that says nothing at all, such as `object` or one that did not compile, is let through.

None of this applies to `BuiltInBridge`, which is ours and is checked by being read. That is why `EntityType`
is a private class inside `CustomBridgeRules` rather than a type of its own.

### More than one bridge at once

`Bridges.Find` returns **every** matching end, not the first. Equal ends are collapsed, which is not cosmetic:
a `Dictionary<K,V>` is both an `IDictionary` and an `IReadOnlyDictionary`, so its `TryGetValue` matches two
lines meaning the same one place.

Two different ends mean the entities came from both places, as for `first.Concat(second)` or
`users.Append(user)`: those members have a line for each. `IncludeSearcher.SearchSources` is the only place that
decides what that is worth, and it applies the rule of the branches of an `if`: every source must have the path
loaded, and the first one that does not gives the answer.

```csharp
private Answer SearchSources(IReadOnlyList<Crossing> crossings, CodePosition position, NavigationPath path)
    => crossings.Count == 0
        ? Answer.Unknown()
        : JoinPaths(crossings.Select(crossing =>
            Search(crossing.Source, position, path.Prepend([.. crossing.Prefix]))));
```

A call is crossed all or nothing: when one of its bridges cannot be crossed, `BridgeCrosser` crosses none, so a
source that cannot be read is never silently skipped.

### What is deliberately not crossed

| Not crossed | Why |
|---|---|
| a property of a library type, such as `page.Items` | an attribute cannot be written on a property, and one naming a property by string is ignored |
| `Cast<T>`, `OfType<T>` | the entity type changes |
| the `f` of `SelectMany(u => u.Friends, (u, f) => ...)` | it came from `u.Friends`, not from the query, so it carries different includes. Following it would need to read the lambda's returned value, which is not done |

Two things are not bridges at all, because there is nothing to name: an array element, `users[0]` over
`User[]`, which Roslyn exposes no member for and which can come from only one value, and `.Include(...)`
itself.

### `EfIncludeReader`: the only code that knows Entity Framework

Every other rule answers "do the entities pass through this call?", which a bridge can say. This one answers
"which property was added?", and no general rule can do that:

```csharp
query.Include(u => u.Profile)   // the analyzer must read the name "Profile" from the lambda
```

It is a bridge as well: `Include(u => u.Orders)` does not load `Profile`, so the search keeps walking back
through it.

It reads Include and ThenInclude the same way: the properties the call adds, `["Settings", "Profile"]` for
`Include(u => u.Settings.Profile)` and `["Profile"]` for `ThenInclude(s => s.Profile)`. The only difference is
where they start: an Include at the entity, a ThenInclude where the chain it is called on ends. Which chain that
is, is a question about the code before it, possibly through variables and branches, so the search answers it,
see [Include chains](#include-chains).

## Reading the code: bodies and positions

`FlowGraph` is one body being analyzed — a method, constructor, local function or lambda — with its control
flow graph from Roslyn. `IncludeFlowHandler` walks its statements and their operations, finds the places to
check and reports the results.

A lambda that becomes a delegate is the difficult case. It has a graph of its own, and the statement that
creates it holds only a reference. `FlowGraph.CreationStatement` is the way back, so a variable captured by a
lambda can be followed out into the method around it:

```csharp
var users = await db.Users.Include(u => u.Profile).ToListAsync();
var timezones = users.Select(u => GetTimezone(u, dto)).ToList();
//                          └─ this lambda has its own FlowGraph. Its CreationStatement is the line
//                             "var timezones = …", and from there "u" is followed back to "users".
```

A lambda passed to `IQueryable` becomes an expression tree, which is data rather than code, but it still has a
graph and is still searched. Its parameter is typed `Expression<Func<TSource, TResult>>`, and the search
reads through the expression to the same `TSource`, so `u` in `query.Select(u => ...)` is filled from `query`.
`Include(u => u.Profile)` is the one lambda read from syntax instead, because there the analyzer needs the
property name and not the entities.

Reads inside such a lambda are not checked: `query.Where(u => u.Profile.IsActive)` is translated to SQL, so
nothing has to be loaded. `FlowGraph.IsExpressionTree` tells them apart; the graph's copies of the code have no
semantic model, so it reads the lambda as written. Calls inside it are still checked: in
`query.Select(u => GetTimezone(u))` EF cannot translate `GetTimezone`, so it runs it on the loaded entities, and
those need the `Include`.

`CodePosition` is a point in execution: a graph, a block, and the number of statements of that block that have
already run. One position answers both questions a backward search needs — `Statement` is the statement that
runs next, and `GetPreviousStatements()` gives the ones that already ran, the nearest first.

## Special cases

### What the compiler rewrites

The control flow graph holds simplified code. These constructs look different from the source:

| Source | In the graph | Why the search still works |
|---|---|---|
| `foreach (var user in users)` | `#1 = users.GetEnumerator(); … user = #1.Current` | `GetEnumerator` and `Current` are annotated, so they pass through to `users`. Over an array the old non-generic `IEnumerator` is used, and it is annotated too. |
| `flag ? a : b`, `a ?? b` | two blocks write `#1`, then they join | both paths are searched |
| `user?.Settings?.Profile` | `#0 = user; #1 = #0.Settings; #1.Profile`, across blocks | each read is checked on its own, and the search follows `#1` back through its write, so `?.` gives the same answers as `.` |
| `user.Profile = new UserProfile { … }` | the target `user.Profile` is captured before the initializer runs, and assigned later | whether a property reference is the left side of a plain `=` is read on the code as written, so it is never mistaken for a read |
| `user = user with { … }`, or `user = x` where `x` spans several statements | the target is captured first, as `#0 = user; … #0 = #1` | the walker takes `#0` to be `user`; a record's copy is a call of its clone method, recognized by its syntax |

`#1` is a temporary variable the compiler creates. The walker treats it as any other variable.

### Loops

A loop goes back to a block that was already read. The walker remembers the blocks it has read; when it comes
back to one it reports `NothingNew`, and the search counts that path as `Loaded` because it adds nothing. So
the search goes around a loop once, reads every write in the loop body, and stops.

The same happens when two branches meet above a block: the second one to arrive gets `NothingNew`, because the
first already read everything above for the same question. The memory is keyed by the variable **and the path**,
so this holds only when both branches ask the same path. In `var target = flag ? user : user.Manager`, one branch
asks `Profile` of `user` and the other `Manager.Profile`; each is read on its own.

### Exceptions

The graph has no jumps for exceptions. The first block of a `catch`, a `catch when` filter or a `finally` has no
incoming jumps, so it looks unreachable. But an exception can leave the `try` block after any statement, so
**every place inside the `try`** counts as a way into the handler. For a `finally` after `try/catch`, the
`catch` blocks are included too. This is the only reason the walker does more than `block.Predecessors`.

### Re-initialization

Assigning to the loaded object, or to a part of it, changes what is loaded from that point on:

| Assignment | Loaded afterwards |
|---|---|
| `user.Settings = x` | `Settings` and everything under it, whatever `x` is, `null` included. The chain in front of `Settings` is still checked before the assignment |
| `user.Address = x` | `Address` and everything under it; other paths keep what the query loaded |
| `user = new User { … }` or `user = user with { … }` | the whole object: it is a new object, so it counts as loaded |
| `user = query` or `user = other` | the value is read as before, so the `Include`s of the query still decide |
| an assignment on one branch only | loaded on that branch; the other branch is read as before |
| an assignment after a use | does not help that use |

Constructor arguments are never read: `new User(settings)` counts as loaded, like any object creation.

Out of scope: an assignment inside a called method, a lambda or a local function, which is not analyzed as
everywhere else; a `foreach` over elements is judged like any other statement, so elements that the query did not
load give INCL002.

### Another name for the path

Only assignments on the variable itself are followed. Objects of the path reached through another name are not
tracked, so when the walk meets such a name it cannot say the path is missing, and gives INCL004 instead of
INCL002. For `Settings.Profile` of `user`:

| Statement above the use | Why the walk stops |
|---|---|
| `settings.Profile = x`, whatever `settings` is | `Profile` is a property of the path, and `settings` may be `user.Settings` |
| `var settings = user.Settings` | an object inside the path got another name, and `Profile` may be set through it |

A property of the path is matched by its symbol, from the type of the variable on (a collection step continues
with its element type), so `manager.Profile` (`User.Profile`) is not `UserSettings.Profile`. Where the type is not
known, as for a compiler temporary, the name decides.

Not a reason to stop:

- `new UserSettings { Profile = x }` and `settings with { Profile = x }`: the object is new, nothing else names it.
- `var profile = user.Settings.Profile`: the end of the path; whatever is set through it does not change whether
  `Profile` is loaded.
- `var other = user`: the entity itself; an assignment through `other` is caught by the first row.

Write through the variable (`user.Settings.Profile = x`) or Include the path to keep the check exact.

## When the analyzer cannot read the code

The analyzer follows only members a bridge is written for. `System.Linq`, EF Core and the collection types are
in `BuiltInBridges`, so they work with no setup. Anything else has to be annotated by the project:

```csharp
var page = query.Paginate(1);   // a library method: nobody annotated it
var user = page.Items[0];       // a library property: nothing can annotate it
```

For a library, the analyzer reports **INCL004**: it cannot read the code. For a method in the project's own
code it reports **INCL002** instead, because that method can be read and it promises nothing. In both cases the
answer is `[PassesIncludes]`, which means "this method hands back the entities it was given":

```csharp
[PassesIncludes(nameof(query))]                      // names the parameter the entities come from
public static PagedResult<User> Paginate(this IQueryable<User> query, int page)
```

For a library the project does not own, the attribute goes on the assembly, before the namespace:

```csharp
[assembly: PassesIncludes(typeof(SomeLib.QueryExtensions), "Paginate", "query")]
```

Assembly attributes are read from the project itself and from every project and package it references, so a
shared project can annotate a library once for the whole solution. An attribute that names a member that does
not exist is **INCL005**, and one the rules do not allow is **INCL006**; both are ignored by the search.

The attribute does not say *which* property is loaded. It only says **where the entities come from**, and the
search continues from there.

### The code fix

Nobody has to write these by hand. INCL004 offers the annotation for the member that stopped the search, and the
work is split between the analyzer, which knows what may be written, and the fix, which knows where to write it.

**What the diagnostic carries.** `Answer.Unknown` names the value that stopped the search and `From`, the end of
the call the search found the entities at: its `Result`, or a `Parameter` of a callback when the search stopped
at a lambda parameter, as the `u` of `items.ForEachItem(u => ...)`. That is the `From` of the bridge that is
missing. `UnreadableMember.GetProperties` turns it into strings on the diagnostic, since that is all a
diagnostic can carry to a code fix:

| Key | Holds |
|---|---|
| `UnreadableType` | the declaring type as written in `typeof(...)`, unbound: `SomeLib.Page<>` |
| `UnreadableMethod` | the method name |
| `UnreadableMethodId` | its documentation id, to find the method again in the solution |
| `UnreadableParameters` | every parameter the entities may come from, comma-separated |
| `UnreadableCallback`, `UnreadableCallbackPosition` | the callback and the position in it, only when the entities arrived through one |

A parameter is offered when `CustomBridgeRules.IsSuggestable` holds for a bridge from `From` to it: the method is
static, and both ends are *known* to hold the same entity. That is stricter than `IsAllowed`, which lets an
`object` through because an annotation somebody wrote is given the benefit of the doubt; a suggestion is not.
Callbacks and `out` parameters are never offered, because entities arrive there, they do not come from there.

No properties means no fix, and that is how every limit is enforced:

| No fix for | Because |
|---|---|
| an instance method | INCL006 would reject it |
| a property, `page.Items` | an attribute cannot describe one |
| a change of entity type, a container of its own that is not `IEnumerable<T>` | no parameter holds the same entity |
| a member that already has a bridge from that end | it is there and only could not be crossed at this call, so a second line would not help |

**Where it is written.** `PassesIncludesCodeFixProvider` finds the method by its id. If its source is in the
solution and its project references the attributes, the attribute goes on the method, with the `using` added only
where it is missing:

```csharp
[PassesIncludes(nameof(items), ToCallback = nameof(action))]
public static void ForEachItem<T>(this IEnumerable<T> items, Action<T> action)
```

Otherwise the line goes into `NavigationIncludes.cs`, created on first use the way Visual Studio keeps
`GlobalSuppressions.cs`, and appended to after that. The fix always names the parameter, even for an extension
method, so the line says the same thing whoever reads it.

One parameter gives one action. Several give a submenu, "Mark TakePage as passing includes from ▸", with one
entry per parameter.

## Files

The folders are subsystems, each answering one question. A class that mostly *does* something is named for the
job it does — `IncludeSearcher`, `WritesWalker`, `BridgeCrosser`, `EfIncludeReader` — and a class that mostly
*is* something keeps a plain noun: `Value`, `Write`, `Answer`, `Bridge`.

**`Search/` — is the property loaded in this value?**

| File | What it does |
|---|---|
| `IncludeSearcher.cs` | The only class that decides. `Check`: reads a value, asks the walker, joins the paths. |
| `WritesWalker.cs` | Where a variable was written: the backward walk through statements, blocks and bodies. |
| `Write.cs` | One thing the walker found. A fact about the code, never a decision. |
| `Value.cs` | What the search looks at: an expression and the position it is read at. |
| `Answer.cs` | What the search decided: `Loaded`, `NotLoaded`, `NotRequiredBy` or `Unknown`. |
| `CodePosition.cs` | A point in execution: graph + block + number of statements already run. |
| `FlowGraph.cs` | One body and its control flow graph. Lists its statements, lambdas and local functions included. |

**`Bridging/` — may the entities move, and where from?**

| File | What it does |
|---|---|
| `Bridge.cs` | One annotated move of entities: a `From` end, a `To` end and a `Step`. |
| `BridgeEnd.cs` | One side of a move: `Result`, `Instance` or `Parameter(name, lambdaPosition)`. |
| `PathStep.cs` | What crossing a bridge does to the path: keep it, or put a selector's member chain in front of it. |
| `Crossing.cs` | One crossed bridge: the value the search continues from, and what goes in front of the path. |
| `Bridges.cs` | Every bridge the compilation can see, the built-in ones included, and the lookups over them. The only place that decides what is followed. |
| `BuiltInBridges.cs` | The catalogue: one line per member of `System.Linq`, EF Core and the collection types that the search may cross. |
| `BuiltInBridge.cs` | One line of that catalogue: the member, the move, and which overloads it describes. |
| `CustomBridge.cs` | One `[assembly: PassesIncludes]`: the member and the move, with the type already resolved. |
| `CustomBridgeRules.cs` | What a bridge somebody writes may say, what the code fix may suggest, and the container table behind the entity-type rule. |
| `PassesIncludesReader.cs` | The attribute, turned into a `Bridge` once for everyone who reads it. |
| `BridgeCrosser.cs` | Which values the entities came from, one method per shape the search stands on. The only file that walks bridges. |

**`Rules/` — what do we report?**

| File | What it does |
|---|---|
| `IncludeFlowHandler.cs` | Finds the places to check, calls `Check`, reports INCL001 – INCL004. |
| `BridgeAttributeHandler.cs` | INCL005 and INCL006: a `[PassesIncludes]` that names nothing, or that the rules do not allow. |
| `NavigationIncludeRulesProvider.cs` | The diagnostic descriptors and their ids. |
| `UnreadableMember.cs` | The member that stopped the search, and what INCL004 carries for the code fix. |

**`Requirements/` — what did the author ask for?**

| File | What it does |
|---|---|
| `AttributeReader.cs` | Reads `[IncludeRequired]`, `[Includes]` and `[TrackIncludeRequired]` from symbols. |
| `IncludeRequirement.cs` | One `[IncludeRequired(parameter, path)]` pair. |
| `NavigationPath.cs` | The path asked for, `Settings.Profile`, and how far an Include chain has matched it. |

**The rest**

| File | What it does |
|---|---|
| `NavigationIncludeAnalyzer.cs` | Registers the two handlers in Roslyn and reads the bridges once per compilation. |
| `EntityFramework/EfIncludeReader.cs` | The only rule that knows EF: reads the property names from `Include(u => u.Profile)` and `ThenInclude`. |
| `Roslyn/RoslynReader.cs` | Roslyn details with no meaning of their own: wrappers, the receiver of a call, lambda syntax. |
| `CodeFixes/PassesIncludesCodeFixProvider.cs` | The code fix for INCL004: writes a `[PassesIncludes]`, on the method or in `NavigationIncludes.cs`. |
