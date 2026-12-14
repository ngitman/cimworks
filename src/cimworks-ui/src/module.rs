// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

//! Turns a built UI module into code the page can run while it's open.

/// A page can't load the same module twice, so the code runs as the body of a function instead. The only difference
/// that matters is the export list at the end, which becomes the function's return value.
pub fn module_to_function(source: &str) -> Result<String, String> {
    if source
        .lines()
        .any(|l| l.starts_with("import ") || l.starts_with("import{") || l.starts_with("import\""))
    {
        return Err("it has import statements; bundle everything, with the game's libraries as window externals".into());
    }
    let (start, open) = source
        .rmatch_indices("export")
        .find_map(|(i, word)| {
            let rest = &source[i + word.len()..];
            let trimmed = rest.trim_start();
            trimmed
                .starts_with('{')
                .then(|| (i, i + word.len() + rest.len() - trimmed.len()))
        })
        .ok_or("it has no `export { ... }` list at the end (still being written?)")?;
    let close = open
        + source[open..]
            .find('}')
            .ok_or("its export list is cut off")?;

    let mut result = String::with_capacity(source.len() + 64);
    result.push_str("\"use strict\";");
    result.push_str(&source[..start]);
    result.push_str("\nreturn {");
    for item in source[open + 1..close]
        .split(',')
        .map(str::trim)
        .filter(|i| !i.is_empty())
    {
        let (local, public) = item.split_once(" as ").unwrap_or((item, item));
        result.push_str(&format!("{}: {}, ", public.trim(), local.trim()));
    }
    result.push_str("};");
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::module_to_function;

    #[test]
    fn converts_webpack_output() {
        let dev = "const a = 1;\nexport { a as default, b as hasCSS };\n";
        assert_eq!(
            module_to_function(dev).unwrap(),
            "\"use strict\";const a = 1;\n\nreturn {default: a, hasCSS: b, };"
        );
        let minified = "var s=\"export {\";export{ke as default,_e as hasCSS};";
        assert!(module_to_function(minified)
            .unwrap()
            .ends_with("\nreturn {default: ke, hasCSS: _e, };"));
    }

    #[test]
    fn refuses_what_it_cannot_run() {
        assert!(module_to_function("const a = 1;").is_err()); // half-written file
        assert!(module_to_function("const a = 1;\nexport { a as def").is_err());
        assert!(module_to_function("import x from \"y\";\nexport { x as default };").is_err());
    }
}
