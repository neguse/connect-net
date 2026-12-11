// Writes patterns and inputs with the answers of Go's regexp package, which is the RE2
// that CEL's matches() means: one JSON object on each line, with the pattern, whether it
// compiles, and for each input whether the pattern matches somewhere in it. The patterns
// are random, from the syntax RE2 has and from what it rejects; the inputs are random
// text, text made to match the pattern, and that text with a change. Run it from this
// directory:
//
//	go run ./corpus <seed> <patterns> > ../../tests/ConnectNet.Tests/Re2Corpus.jsonl
package main

import (
	"bufio"
	"encoding/json"
	"math/rand/v2"
	"os"
	"regexp"
	"regexp/syntax"
	"strconv"
	"strings"
	"unicode"
)

type entry struct {
	Pattern  string   `json:"pattern"`
	Compiles bool     `json:"compiles"`
	Inputs   []string `json:"inputs,omitempty"`
	Matches  []bool   `json:"matches,omitempty"`
}

var random *rand.Rand

// Whether the pattern being written may take what RE2 rejects.
var spoiled bool

func pick(from []string) string { return from[random.IntN(len(from))] }

func choose(valid, invalid []string) string {
	if spoiled && random.IntN(8) == 0 {
		return pick(invalid)
	}
	return pick(valid)
}

var literals = []string{
	"a", "b", "c", "A", "Z", "k", "K", "s", "0", "9", "_", "-", " ", "é", "ß", "ſ", "\u212A", "σ", "ς", "Σ", "α",
	"𝒳", "😀", "𠮷", "\U000E0041", "]", "}", "{", ",", ":", "=", "<", ">", "!", "#", "'",
	`\n`, `\t`, `\.`, `\\`, `\x41`, `\x{1F600}`, `\x{10FFFF}`, `\101`, `\0`, `\012`, `\_`, `\-`, `\/`, `\a`, `\f`, `\v`, `\r`,
}

var badLiterals = []string{`\x{110000}`, `\x{}`, `\x4`, `\xg1`, `\7`, `\8`, `\é`, `\e`, `\1`, `\k`, `\`}

var sets = []string{
	".", ".", `\d`, `\D`, `\w`, `\W`, `\s`, `\S`,
	`\pL`, `\PL`, `\pN`, `\pZ`, `\p{L}`, `\p{Lu}`, `\p{^Lu}`, `\P{^Lu}`, `\p{Ll}`, `\p{Greek}`, `\p{greek}`,
	`\p{GREEK}`, `\p{Han}`, `\P{Han}`, `\p{Latin}`, `\p{Letter}`, `\p{Uppercase_Letter}`, `\p{uppercase letter}`,
	`\p{Any}`, `\p{any}`, `\P{Any}`, `\p{Assigned}`, `\P{Assigned}`, `\p{ASCII}`, `\p{LC}`, `\p{lc}`, `\p{Cn}`, `\p{C}`,
	`\p{Cf}`, `\P{Cf}`, `\p{Cs}`, `\p{Co}`, `\p{Zs}`, `\p{M}`, `\p{Nd}`, `\p{Sm}`, `\p{Old_Italic}`, `\p{olditalic}`,
	`\p{Old Italic}`, `\p{Hiragana}`, `\p{Cyrillic}`, `\p{Common}`, `\p{Inherited}`, `\p{punct}`, `\p{digit}`,
}

var badSets = []string{`\pé`, `\p{Foo}`, `\p{}`, `\p{L`, `\p`, `\p{^}`}

var members = []string{
	"a", "b", "k", "K", "s", "z", "A", "0", "9", "_", " ", "é", "ſ", "\u212A", "α", "😀", "𠮷", "\U000E0041",
	"a-z", "A-Z", "0-9", "a-c", "α-ω", "j-l", "J-L", "\\x{10000}-\\x{10FFFF}", "\\x00-\\x{10FFFF}", "!-~",
	`\d`, `\D`, `\w`, `\W`, `\s`, `\S`, `\pL`, `\PL`, `\p{L}`, `\P{L}`, `\p{Greek}`, `\p{^Greek}`, `\p{Lu}`, `\P{Cf}`,
	"[:alpha:]", "[:^alpha:]", "[:word:]", "[:space:]", "[:punct:]", "[:upper:]", "[:^upper:]", "[:xdigit:]",
	"[:alpha", "-", `\-`, `\]`, "^", "[", `\n`, `\t`, `\\`, `\x41`, `\101`, `\.`, ".", "*", "|", "(",
}

var badMembers = []string{"z-a", `a-\d`, "[:foo:]", "[:^:]", `\b`, `\Q`, `\pé`, `\8`}

var asserts = []string{"^", "$", `\A`, `\z`, `\b`, `\B`, "(?m:^)", "(?m:$)"}

var badAsserts = []string{`\Z`, `\C`, `\G`, `\E`}

var quoted = []string{`\Qa.b\E`, `\Q*+?\E`, `\Qk\E`, `\Q\E`, `\Q[a]\E`, `\Q\\E`}

var quantifiers = []string{
	"", "", "", "", "", "", "*", "+", "?", "*?", "+?", "??", "{2}", "{1,3}", "{0,2}?", "{2,}", "{0}", "{0,0}",
	"{0,}", "{1}", "{,3}", "{01}", "{2}?", "{1,", "{3", "{1,2", "{a}",
}

var largeQuantifiers = []string{"{1000}", "{999,1000}", "{500}", "{31,}", "{32}"}

var badQuantifiers = []string{"{3,1}", "{1001}", "{2}{3}", "**", "+*", "?+", "{100000000000}", "{1,100000000000}", "{2}*"}

var groups = []string{
	"(", "(", "(?:", "(?:", "(?i:", "(?m:", "(?s:", "(?U:", "(?-s:", "(?i-m:", "(?is:", "(?-i:", "(?P<n>", "(?<n>", "(?P<1a_>",
}

var badGroups = []string{"(?P<n", "(?P<a-b>", "(?P<>", "(?P=n)", "(?=", "(?!", "(?<=", "(?<!", "(?#", "(?'n'", "(?i", "(?z:", "(?i-:", "(?"}

var switches = []string{"(?i)", "(?i)", "(?m)", "(?s)", "(?U)", "(?-i)", "(?-m)", "(?i-s)", "(?)", "(?im)"}

var badSwitches = []string{"(?-)", "(?i-)", "(?--i)", "(?i--m)", "(?x)"}

func class() string {
	var b strings.Builder
	b.WriteString("[")
	if random.IntN(3) == 0 {
		b.WriteString("^")
	}
	if random.IntN(12) == 0 {
		b.WriteString("]")
	}
	for n := random.IntN(4); n >= 0; n-- {
		b.WriteString(choose(members, badMembers))
	}
	if random.IntN(12) == 0 {
		b.WriteString("-")
	}
	if !spoiled || random.IntN(10) != 0 {
		b.WriteString("]")
	}
	return b.String()
}

func atom() string {
	switch n := random.IntN(20); {
	case n < 8:
		return choose(literals, badLiterals)
	case n < 12:
		return choose(sets, badSets)
	case n < 16:
		return class()
	case n < 18:
		return choose(asserts, badAsserts)
	case n < 19:
		return pick(quoted)
	default:
		return choose(switches, badSwitches)
	}
}

func quantifier() string {
	if random.IntN(200) == 0 {
		return pick(largeQuantifiers)
	}
	return choose(quantifiers, badQuantifiers)
}

func piece(depth int) string {
	n := random.IntN(10)
	if depth > 0 && n < 3 {
		return choose(groups, badGroups) + sequence(depth-1) + ")" + quantifier()
	}
	if depth > 0 && n == 3 {
		return "(?:" + sequence(depth-1) + "|" + sequence(depth-1) + ")" + quantifier()
	}
	if n == 4 && random.IntN(3) == 0 {
		return choose([]string{"|", "||", "()", "(|)"}, []string{"(", ")", "*", "+", "?", "{2}"})
	}
	return atom() + quantifier()
}

func sequence(depth int) string {
	var b strings.Builder
	for n := random.IntN(4); n >= 0; n-- {
		b.WriteString(piece(depth))
	}
	return b.String()
}

var letters = []string{
	"a", "b", "c", "A", "Z", "k", "K", "s", "S", "z", "0", "9", "_", "-", " ", "é", "ß", "ſ", "K", "σ", "ς",
	"Σ", "α", "ω", "𝒳", "😀", "𠮷", "\U000E0041", "­", "͸", "�", "\U0010FFFF", "\n", "\n", "\n", "\t", ".",
	"{", "]", "\\", "*", "\x00", " ", "漢", "я",
}

func text() string {
	var b strings.Builder
	for n := random.IntN(7); n > 0; n-- {
		b.WriteString(pick(letters))
	}
	return b.String()
}

// sample writes a text the expression matches, as far as its conditions on positions allow.
func sample(b *strings.Builder, re *syntax.Regexp) {
	switch re.Op {
	case syntax.OpLiteral:
		for _, r := range re.Rune {
			if re.Flags&syntax.FoldCase != 0 && random.IntN(2) == 0 {
				r = unicode.SimpleFold(r)
			}
			b.WriteRune(r)
		}
	case syntax.OpCharClass:
		if len(re.Rune) > 0 {
			i := 2 * random.IntN(len(re.Rune)/2)
			lo, hi := re.Rune[i], re.Rune[i+1]
			switch random.IntN(3) {
			case 0:
				b.WriteRune(lo)
			case 1:
				b.WriteRune(hi)
			default:
				b.WriteRune(lo + rune(random.Int64N(int64(hi-lo)+1)))
			}
		}
	case syntax.OpAnyCharNotNL, syntax.OpAnyChar:
		b.WriteString(pick(letters))
	case syntax.OpBeginLine, syntax.OpEndLine:
		// A line begins after a line feed and ends before one.
		if random.IntN(2) == 0 {
			b.WriteString("\n")
		}
	case syntax.OpCapture:
		sample(b, re.Sub[0])
	case syntax.OpStar, syntax.OpPlus, syntax.OpQuest, syntax.OpRepeat:
		min, max := re.Min, re.Max
		switch re.Op {
		case syntax.OpStar:
			min, max = 0, 3
		case syntax.OpPlus:
			min, max = 1, 3
		case syntax.OpQuest:
			min, max = 0, 1
		}
		if max < 0 || max > min+3 {
			max = min + 3
		}
		for n := min + random.IntN(max-min+1); n > 0 && b.Len() < 2048; n-- {
			sample(b, re.Sub[0])
		}
	case syntax.OpConcat:
		for _, sub := range re.Sub {
			sample(b, sub)
		}
	case syntax.OpAlternate:
		sample(b, re.Sub[random.IntN(len(re.Sub))])
	}
}

// change returns the text with one character taken out, put in or replaced.
func change(s string) string {
	runes := []rune(s)
	at := random.IntN(len(runes) + 1)
	other := []rune(pick(letters))
	switch {
	case at < len(runes) && random.IntN(3) == 0:
		return string(runes[:at]) + string(runes[at+1:])
	case at < len(runes) && random.IntN(2) == 0:
		return string(runes[:at]) + string(other) + string(runes[at+1:])
	default:
		return string(runes[:at]) + string(other) + string(runes[at:])
	}
}

func main() {
	seed, _ := strconv.ParseUint(os.Args[1], 10, 64)
	count, _ := strconv.Atoi(os.Args[2])
	random = rand.New(rand.NewPCG(seed, 0))

	w := bufio.NewWriter(os.Stdout)
	defer w.Flush()
	out := json.NewEncoder(w)
	out.SetEscapeHTML(false)
	for ; count > 0; count-- {
		spoiled = random.IntN(4) == 0
		e := entry{Pattern: sequence(2)}
		re, err := regexp.Compile(e.Pattern)
		if err == nil {
			e.Compiles = true
			tree, _ := syntax.Parse(e.Pattern, syntax.Perl)
			for i := 0; i < 12; i++ {
				var b strings.Builder
				if i >= 6 {
					sample(&b, tree)
				}
				input := b.String()
				if i < 6 {
					input = text()
				} else if i >= 9 {
					input = change(input)
				}
				input = strings.ToValidUTF8(input, "�")
				e.Inputs = append(e.Inputs, input)
				e.Matches = append(e.Matches, re.MatchString(input))
			}
		}
		if err := out.Encode(e); err != nil {
			panic(err)
		}
	}
}
