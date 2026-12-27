Coding:
Here are some basic coding guidelines:
1. Keep it simple, stupid: Easy to understand code is best, reject and return early.
1. You aren't gonna need it: Avoid building what you don't need now. Eliminate dead code.
1. Single Responsibility / Separation of Concerns: Each system, module, class and function should have one job.
1. Comments: Let clear code show what happens; comments, why.
1. No fallbacks: Functions should have clear invariants and constraints. If inputs fail invariants and constraints, fail early instead of having fallbacks. 

Style:
1. Always lint.

Testing:
1. Tautological tests are evil.