namespace AQueen.Types;

// Decimal-as-string to avoid floating-point drift across language and JSON boundaries.
// See docs/03-execution-truth.md §3.8.
public readonly record struct Money(string Currency, string Amount);
