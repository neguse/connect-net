# Protobuf validation and CEL

`ConnectNet.Validation` validates server requests against `buf.validate` rules,
including custom CEL expressions. It targets .NET 10, independently of the
.NET Standard 2.1 client and shared RPC types. Validation on Unity is not a
requirement. The validator and its CEL evaluator are maintained in this repository;
no external CEL engine is a runtime dependency.

## Public contract

`ProtoValidator.Validate(IMessage)` returns a `ValidationResult`. Invalid input
produces violations; invalid schemas or expressions produce a compilation
exception, and evaluation failures produce a separate evaluation exception.
An invalid schema must never be treated as valid input or an `InvalidArgument`
response caused by the caller. Compilation validates rule types, field references,
overloads, and CEL result types before evaluation, including rules on absent fields.

Existing constructors, `IgnoreUnsupportedRules`, `ValidationResult`, `Violation`,
and `ValidateInterceptor` remain available. The explicit unsupported-rule opt-out
only skips an unsupported feature; it must not suppress malformed rules, invalid
types, compilation failures, or exhausted evaluation budgets.

The interceptor validates the request of a unary RPC and every request message of a
streaming RPC as the service reads it, and returns `InvalidArgument` with a
`buf.validate.Violations` detail. A streaming RPC ends at the first message that is
not valid.
Standalone validation remains available on the server runtime. `Buf.Validate`
generated types continue to belong to this assembly so callers do not acquire a
second, incompatible copy of the extension types.

## Implementation

The CEL evaluator is an internal module of `ConnectNet.Validation`, with no new
public general-purpose expression API. Its syntax, checking, and evaluation layers
do not depend on Connect or Protobuf. A Protobuf adapter supplies message types,
field access and presence, enums, extensions, and well-known types.

The pipeline is source -> lexer -> parser and macro expansion -> typed expression
-> immutable evaluation plan. Source positions survive macro expansion for
diagnostics. Compiled plans may be shared across requests; activation values,
time, cost counters, cancellation, and violations belong to one validation call.

CEL values distinguish signed 64-bit integers, unsigned 64-bit integers, doubles,
Unicode strings, bytes, booleans, null, lists, maps, objects, types, and errors.
Arithmetic observes CEL overflow and conversion semantics. Strings count Unicode
code points. Timestamp and duration arithmetic retains nanosecond precision.
Equality, numeric comparison, map key lookup, short-circuiting, and error propagation
follow CEL rather than C# coercion rules. `has()` uses descriptor presence semantics.
Comprehension macros have lexical bindings that cannot leak into an outer scope.

Regular expressions are RE2 in the dialect of Go's `regexp` package, which is what
protovalidate-go and cel-go match with: the patterns it accepts are accepted, the ones
it rejects are rejected, and the same text matches. The validator has its own matcher
for them and uses no regular expression engine of .NET, none of which is a
compatibility oracle. A pattern is parsed into a program that is run over the code
points of the text for all of its alternatives at once. Nothing backtracks, so a match
takes work in proportion to the text and the program, whatever the pattern, and that
work is counted as it is done.
Classes are sets of code points. Shorthand and POSIX classes are ASCII, a Unicode class
holds its category or script as the Unicode tables of Go have it, above U+FFFF too, and
`(?i)` is Unicode simple case folding. A lone surrogate in the text is U+FFFD, as it is
when the text is encoded, and a surrogate written in a pattern as a code point matches
nothing. A pattern RE2 rejects is an error of the rule that uses it.

Descriptors are compiled into message plans. The cache is keyed by descriptor
identity and does not permanently root dynamically loaded descriptors. Recursive
message schemas use plan references rather than recursive compilation. The entire
reachable schema is checked before the first message is evaluated.

## Rule evaluation

Standard rules execute the CEL definitions embedded in `validate.proto`.
Custom `cel`, `cel_expression`, and predefined extension rules use the same engine.
The environment binds `this`, `rules`, `rule`, and one `now` captured at the start
of validation. A rule's message and result are combined according to the pinned
Protovalidate contract; a false shorthand expression receives its prescribed
default message.

Structural rules remain descriptor operations: required/presence/ignore,
message-level and native oneof rules, collection traversal, enum definitions,
and Any type URL membership. Field and rule paths are structured while evaluating,
including map key versus value violations. Public textual paths are rendered at
the API boundary. Error details retain the full structured paths.

Protobuf adaptation covers proto2, proto3 and editions, extension fields, wrappers,
Any, Struct/Value/ListValue, Timestamp, Duration and FieldMask. Type registries include
transitive file dependencies. Field numbers, not CLR or JSON spelling, identify
fields in plans.

The items of a repeated field and the values of a map field are converted when a
rule reads them. A rule that reads none of them, such as an element count, does not
depend on what they hold. An `Any` whose type the registry does not have has no CEL
value; reading it is an evaluation failure.
A message value converts a field the first time a rule selects it and keeps the
result, so a rule that selects one field for every item of the message, as
`this.counts.all(k, this.counts[k] > 0)` does, converts it once.

## Resource limits

The existing default limits remain: 32 nested messages, 100 materialized violations,
and 512 characters per stored violation message. Reaching the violation limit stops
evaluation and marks the result truncated; the interceptor emits its truncation
marker. Truncation happens before constructing an unbounded diagnostic string.

One validation-wide budget covers CEL operations, comprehension iterations,
collection traversal, the strings and bytes a function reads, and produced
collection/string/byte values. A function's work is linear in what it is
charged, so repeating a call cannot outrun the budget. Nested rules
and repeated elements cannot reset it. A regular expression match is charged for the
instructions of the program it reaches and stops at what is left of the budget, and
compiling a pattern is charged to the evaluation that compiles it. A pattern is bounded
by itself as well: by the work of compiling it, by its nesting, and by the copies its
counted repetitions make. Evaluation has a finite default budget and
supports cancellation. Budget exhaustion is an evaluation failure and never a
successful or partially successful validation. It is told apart from a rule that
fails: reaching a limit follows from what the message holds, so the interceptor
answers it with `ResourceExhausted`, where a failed rule stays an internal error. Parsing and checking also bound
source size, AST size and nesting before the CLR stack can overflow. Recursive
object graphs must terminate through a checked limit.

Comparing two values, looking a key up and copying a value into a message read what
they are given, and a comprehension may do any of them once for every item. Each is
charged for what it reads: a comparison for the text or bytes the two values share and
for each item of an aggregate it gets to, a lookup or a new map entry for the text of a
string key, a constructed message for the items and bytes it copies and for a message
it packs into an `Any` or renders as JSON. Converting a field is not charged: it happens
once for each message value, so the message bounds it.

The parser's recursion limit does not reach into the bytes a `google.protobuf.Any`
packs, so the nesting limit also applies to what a rule reads: converting an `Any`
to a CEL value and comparing messages follow at most 32 nested messages, an unpacked
`Any` counting as one. Going past that is an evaluation failure.

The precise budget units and defaults are part of the evaluator API tests. They
must allow every bounded official conformance input with default settings while
rejecting deliberately excessive inputs. No unbounded execution mode is used by
the server interceptor.

What a message supplies does not stay behind after its validation. A time zone name
is looked up only when it has the form of a name in the time zone database, and is
remembered only when it resolves; each lookup the platform has to make is charged to
the budget. Compiled patterns are cached up to a fixed number of patterns and a fixed
sum of their sizes, and when a pattern does not fit, the cache is emptied and refills
from the patterns in use.

## Verification

The compatibility baselines are immutable upstream revisions:

- CEL: `cel-expr/cel-spec@59505c14f3187e6eb9684fbd3d07146f614c6148`.
- Protovalidate: `bufbuild/protovalidate@3807e3d1c38b48295eae269e2f3b97cee668edd3`.

Conformance tooling obtains its schemas and test corpus from these upstream
revisions, with their license notices. The CEL harness exercises the official suite with the
environment requested by each test; alternate enum modes are explicit. The
Protovalidate executor speaks the official binary stdin/stdout harness protocol.

The CEL corpus is the `tests/simple/testdata` suite of the pinned cel-spec
revision. Its scope follows the environment Protovalidate defines for every
implementation: the CEL standard library, the strings extension (including
`format`, which renders every standard rule message), the Protovalidate
functions, UTC as the default time zone, and cross-type numeric comparisons.
No optional types, bindings, math, encoders, protos, lists or sets extension is
enabled, so the suites that exercise only those are outside the contract.

- Required, every case: `basic`, `comparisons`, `conversions`, `dynamic`,
  `enums`, `fields`, `fp_math`, `integer_math`, `lists`, `logic`, `macros`,
  `namespace`, `parse`, `plumbing`, `proto2`, `proto3`, `string`,
  `string_ext`, `timestamps`, `wrappers` (1,958 cases at the pinned revision).
- Excluded: `bindings_ext`, `block_ext`, `encoders_ext`, `macros2` (the
  two-variable comprehension extension), `math_ext`, `network_ext`,
  `optionals`, `proto2_ext`, `unknowns`.
- Reported but not gating: `type_deduction`. Protovalidate only needs the
  checker to accept or reject an expression and to know its result type.

A required file is run in full. Skipping individual cases inside a required
file is not permitted; a case that cannot pass is a defect to fix or a
documented deviation agreed before merge, never an entry in an ignore list.

Acceptance requires all of the following, with no ignored failures:

1. Existing RPC unit and integration tests pass; intentional changes to validation
   assertions correspond to the upstream contract, not weakened assertions.
2. CEL conformance passes for every required file of the pinned corpus, with
   per-file test counts checked so an empty or partially discovered corpus
   cannot pass.
3. All 2,872 pinned Protovalidate cases pass with `--strict_error --strict_message`.
4. Regression tests cover ASCII regex classes, nanosecond time, numeric boundaries,
   absent fields, nested map/repeated rules, extension identity and recursive schemas.
   The regular expression matcher answers a corpus of random patterns and texts as Go's
   `regexp` answers it; `tools/re2-reference` writes the corpus and the Unicode tables.
5. Limits and cancellation tests demonstrate bounded violations, traversal,
   comprehensions, output construction, compilation and diagnostic allocation.
6. Concurrent validations share plans without sharing request state; separate
   descriptors with the same full name cannot reuse the wrong schema.
7. A packed validation package is consumed by a separate .NET 10 smoke application,
   including a cross-field CEL rule and decoding the interceptor's error detail.

The same pinned conformance commands run in CI, including strict comparisons.
Unit tests cover each layer as it is introduced rather than relying on the final
integration suite to discover elementary failures.

## Release

Package publication belongs to the repository owner. After publication, the package
smoke application and strict conformance runner are executed against the published
version, not a project reference. A consumer can roll back by pinning the preceding
package version. No persistent data migration is involved. Observable changes from
the handwritten evaluators are listed in [validation-migration.md](validation-migration.md).
