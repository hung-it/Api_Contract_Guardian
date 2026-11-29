# Compatibility policy v1

```yaml
version: 1
compatibility:
  fail_on: [ERR]
  fail_on_unknown: true
```

Run `guardian compare --base base.json --candidate candidate.json --policy .guardian.yml --out reports`. Without `--policy`, Guardian uses the policy above. An explicit missing or invalid policy returns exit `5` and writes `INVALID_POLICY` when an output directory is supplied.

`fail_on` accepts `INFO`, `WARN` and `ERR`. The lowest severity in the list is the threshold. For example, `[WARN, ERR]` blocks WARN and ERR findings. `rules` optionally maps known rule IDs to a severity before the threshold is evaluated. The supported IDs are:

- `endpoint-added`
- `api-path-removed-without-deprecation`
- `api-removed-without-deprecation`
- `request-parameter-became-required`
- `new-required-request-property`
- `new-optional-request-parameter` (INFO)
- `new-optional-request-property` (INFO)
- `request-body-additional-properties-disallowed` (ERR)
- `request-body-additional-properties-narrowed` (ERR)
- `request-body-media-type-added` (INFO)
- `request-body-media-type-removed` (ERR)
- `request-body-optional-property-narrowed` (ERR)
- `request-property-min-length-decreased` (INFO)
- `request-property-min-length-increased` (ERR)
- `request-property-min-length-set` (ERR)
- `request-property-min-length-unset` (INFO)
- `request-property-enum-value-removed`
- `request-property-type-changed` (ERR)
- `request-property-type-generalized` (INFO)
- `response-body-additional-properties-widened` (ERR)
- `response-property-became-optional` (ERR)
- `response-property-type-changed`
- `response-required-property-removed`

The additional-properties rules check closure and narrowing of an existing request object
that can accept additional properties. They cover unrestricted values and plain type
domains, including the difference between numbers and integers.
Adding an optional property can narrow the previously allowed value for that key.
The supplemental checks cover nested properties, array items and internal references.
A validation change in a composed schema that the comparison cannot prove compatible
produces the UNKNOWN finding `request-body-compatibility-unproven`. Description and
example edits and reordering unchanged `allOf` branches leave the validation shape unchanged.

Adding a request requirement or removing a response requirement for a name outside
`properties` can produce an UNKNOWN finding. Required properties are also considered
when other constraints such as `enum`, `const` or composition affect validation.
The comparison follows internal references
one hop at a time to retain validation keywords that appear next to intermediate `$ref`s.

For response bodies, the candidate's additional-property values must fit the baseline.
This check pairs operations, response codes and media types and follows nested properties,
array items and internal references. An affected response schema that cannot be compared
produces the UNKNOWN finding `response-body-compatibility-unproven`.
For OpenAPI 3.1, the supplemental checks compare `prefixItems` by index and use `items`
for subsequent positions. An item schema proven impossible also makes later positions
unreachable in the source array. Changed response validation involving composition,
dependencies, `if` with `then` or `else`, `unevaluatedProperties` or `unevaluatedItems`
can produce an UNKNOWN finding when its effect is uncertain.

Complex validation changes in matched request parameters and response headers can
produce `request-parameter-compatibility-unproven` and
`response-header-compatibility-unproven`. Operation-level parameters override
declarations inherited from their path. Webhook and callback contract changes,
including changes to referenced definitions, produce UNKNOWN and require review
under the default policy.

An unmapped finding stays UNKNOWN. With `fail_on_unknown: true`, UNKNOWN yields `INDETERMINATE` and exit `2`, even if there are ERR findings. With `false`, known findings decide the verdict. A known finding at or above the effective threshold yields `FAIL` and exit `2`. Otherwise the report is `PASS` and the exit code is `0`.

An invalid spec yields `INDETERMINATE` and exit `3`. Engine errors yield `INDETERMINATE` and exit `4`. The JSON and Markdown reports include the effective findings and the SHA-256 of the policy bytes used. In CI, the baseline and policy come from a single protected target commit.
