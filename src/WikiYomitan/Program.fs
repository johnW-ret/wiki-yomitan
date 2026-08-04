module WikiYomitan.Program

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open WikiYomitan

/// Kept per article so redirect entries can quote their target and mine its
/// lead for the redirect title's own reading. Gloss is the same string the
/// article entry holds, so this costs a reference, not a copy.
[<Struct>]
type private ArticleRecord = { Gloss: string; Reading: string }

let private disambigSuffix = Regex(@"\s*\([^()]*\)$", RegexOptions.Compiled)

/// "円城寺 (飛騨市神岡町船津)" is looked up as "円城寺"; the full title stays in the link.
let private lookupTerm (title: string) =
    let stripped = disambigSuffix.Replace(title, "")
    if stripped.Length > 0 then stripped else title

/// Whether a redirect entry earns its place. A redirect with a reading is
/// always kept (the payoff case: 周濠【しゅうごう】, mined from 周溝's lead). A
/// readingless redirect is kept only when it is self-reading — a kana/latin
/// term whose surface already *is* its reading (ISO, アラビア語). A readingless
/// term containing kanji is dropped: whether its reading is inferrable from the
/// parts (心因性疾患) or it is a genuinely rare word (翡翠, 下剋上, 饂飩), a proper
/// kokugo dictionary already carries the reading — while as a long readingless
/// entry it would outrank the shorter reading-bearing terms it contains in the
/// app's longest-match OCR. (Measured against the installed 旺文社/大辞泉/大辞林/
/// 日国 dictionaries, the readingless-kanji redirects unique to Wikipedia were
/// proper nouns and kyūjitai variants of covered words, not vocabulary.)
let keepRedirect (term: string) (reading: string) =
    reading <> "" || not (Seq.exists Wikitext.isKanji term)

type private Options =
    { OutputPath: string
      DumpDate: string
      Limit: int option }

let private parseArgs (argv: string array) =
    let rec go opts =
        function
        | "--limit" :: n :: rest -> go { opts with Limit = Some(int n) } rest
        | "--date" :: d :: rest -> go { opts with DumpDate = d } rest
        | out :: rest -> go { opts with OutputPath = out } rest
        | [] -> opts

    go
        { OutputPath = "jawiki-yomitan.zip"
          DumpDate = DateOnly.FromDateTime(DateTime.Today).ToString "yyyy-MM-dd"
          Limit = None }
        (List.ofArray argv)

[<EntryPoint>]
let main argv =
    let options = parseArgs argv

    let articles = Dictionary<string, ArticleRecord>()
    let redirects = List<struct (string * string)>()
    let mutable pagesSeen = 0

    let pages =
        Dump.readPages (Console.OpenStandardInput())
        |> match options.Limit with
           | Some n -> Seq.truncate n
           | None -> id

    let articleEntries =
        seq {
            for page in pages do
                pagesSeen <- pagesSeen + 1

                if pagesSeen % 100_000 = 0 then
                    eprintfn $"...{pagesSeen} pages ({articles.Count} articles, {redirects.Count} redirects)"

                match page with
                | Dump.Redirect(source, target) -> redirects.Add(struct (source, target))
                | Dump.Article(title, wikitext) ->
                    match Wikitext.extractLead wikitext with
                    | None -> ()
                    | Some lead ->
                        let reading =
                            lead.Reading |> Option.map _.Value |> Option.defaultValue ""

                        articles[title] <- { Gloss = lead.Gloss; Reading = reading }

                        yield
                            { Yomitan.Term = lookupTerm title
                              Yomitan.Reading = reading
                              Yomitan.ArticleTitle = title
                              Yomitan.Kind = Yomitan.ArticleEntry lead.Gloss }
        }

    // Redirect entries can only be built after every page has been seen, so
    // they are appended lazily behind the article stream.
    let redirectEntries =
        seq {
            let redirectMap = Dictionary<string, string>()

            for struct (source, target) in redirects do
                redirectMap[source] <- target

            // A redirect's target may itself be a redirect; follow a few hops.
            let resolve target =
                let mutable current = target
                let mutable hops = 0

                while hops < 3 && not (articles.ContainsKey current) && redirectMap.ContainsKey current do
                    current <- redirectMap[current]
                    hops <- hops + 1

                if articles.ContainsKey current then Some current else None

            for struct (source, target) in redirects do
                match resolve target with
                | None -> ()
                | Some resolved ->
                    let record = articles[resolved]
                    let term = lookupTerm source

                    let reading =
                        Wikitext.findTermReading term record.Gloss
                        |> Option.map _.Value
                        |> Option.defaultValue ""

                    if keepRedirect term reading then
                        yield
                            { Yomitan.Term = term
                              Yomitan.Reading = reading
                              Yomitan.ArticleTitle = source
                              // the target's gloss whole: it is already sentence-
                              // bounded at maxGlossLength, and cutting it shorter
                              // can drop exactly the variant sentence that mentions
                              // this redirect (周濠 in 周溝's lead)
                              Yomitan.Kind = Yomitan.RedirectEntry(resolved, record.Gloss) }
        }

    let total =
        Seq.append articleEntries redirectEntries
        |> Yomitan.write options.OutputPath options.DumpDate 25_000

    eprintfn
        $"done: {pagesSeen} pages -> {articles.Count} article entries + {total - articles.Count} redirect entries -> {options.OutputPath}"

    0
