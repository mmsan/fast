'use strict'
const fs = require('node:fs')
const path = require('node:path')
const os = require('node:os')
const {createHash, randomUUID} = require('node:crypto')
const {execFileSync} = require('node:child_process')
const {isDeepStrictEqual} = require('node:util')
const [target, mode] = process.argv.slice(2)
const name = 'fastjs-runtime'
const runtime = 'node_modules/' + name
const lockFile = 'package-lock.json'
const stage = 'node_modules/.fastgoto-runtime-' + target
const read = file => fs.readFileSync(file, 'utf8')
const json = file => JSON.parse(read(file))
const plain = file => fs.lstatSync(file, {throwIfNoEntry: false})?.isSymbolicLink() === false
const fingerprint = () => createHash('sha256').update(read('package.json')).update('\0').update(read(lockFile)).digest('hex')

/** Check a stable npm release against the starter tag or a simple compatible range. */
function eligible(spec, current) {
  const stable = /^\d+\.\d+\.\d+$/
  if (!stable.test(target) || !stable.test(current)) return false
  const compare = (a, b) => a.localeCompare(b, 'en', {numeric: true})
  if (compare(target, current) <= 0) return false
  if (spec === 'latest') return true
  if (!/^[~^]\d+\.\d+\.\d+$/.test(spec) || compare(target, spec.slice(1)) < 0) return false
  const [major, minor, patch] = spec.slice(1).split('.')
  const parts = target.split('.')
  return parts[0] === major && (spec[0] === '^' && major !== '0' ||
    parts[1] === minor && (spec[0] === '~' || minor !== '0' || parts[2] === patch))
}

/** Resolve in a disposable npm project. Keep existing packages outside the runtime subtree intact. */
function prepare(lock, before) {
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'fastgoto-npm-'))
  const work = stage + '-' + randomUUID()
  fs.mkdirSync(work)
  try {
    for (const file of ['package.json', lockFile]) fs.copyFileSync(file, path.join(temp, file))
    const cli = path.join(path.dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js')
    execFileSync(process.execPath, [cli, 'install', name + '@' + target, '--save-exact',
      '--ignore-scripts', '--no-audit', '--no-fund', '--no-bin-links', '--engine-strict',
      '--fetch-retries=1', '--registry=https://registry.npmjs.org/'],
      {cwd: temp, windowsHide: true, stdio: 'ignore', timeout: 180000})
    const next = json(path.join(temp, lockFile)).packages
    const inside = key => key === runtime || key.startsWith(runtime + '/')
    if (next[runtime]?.version !== target || !next[runtime].integrity ||
        !fs.existsSync(path.join(temp, runtime, 'fast.js'))) return
    for (const [key, value] of Object.entries(lock.packages)) {
      if (key && !inside(key) && (!next[key] || next[key].version !== value.version ||
          next[key].integrity !== value.integrity)) return
    }
    const additions = Object.keys(next).filter(key => key && !inside(key) && !lock.packages[key])
    if (additions.some(key => !validAddition(key) || next[key].hasInstallScript || next[key].bin)) return
    for (const key of Object.keys(lock.packages)) if (inside(key)) delete lock.packages[key]
    for (const key of Object.keys(next)) if (inside(key) || additions.includes(key)) lock.packages[key] = next[key]
    for (const key of [runtime, ...additions]) {
      if (key !== runtime && !fs.existsSync(path.join(temp, key)) && next[key].optional) continue
      fs.cpSync(path.join(temp, key), path.join(work, key), {recursive: true})
    }
    fs.writeFileSync(work + '/' + lockFile, JSON.stringify(lock, null, 2) + '\n')
    fs.writeFileSync(work + '/ready.json', JSON.stringify({before, additions, target}))
    if (fingerprint() === before) fs.renameSync(work, stage)
  } finally {
    fs.rmSync(temp, {recursive: true, force: true})
    fs.rmSync(work, {recursive: true, force: true})
  }
}

/** Only allow new top-level packages, never writes inside another installed dependency. */
function validAddition(key) {
  return /^node_modules\/(?:@[\w-][\w.-]*\/)?[\w-][\w.-]*$/.test(key) &&
    key.toLowerCase() !== runtime && !key.split('/').some(part => part.endsWith('.'))
}

/** Commit only at a cold service start, reversing completed moves on a failed rename. */
function apply(before) {
  if (!plain(stage) || !plain(stage + '/ready.json')) return
  const ready = json(stage + '/ready.json')
  if (ready.target !== target || !Array.isArray(ready.additions)) return
  if (ready.before !== before) {
    fs.rmSync(stage, {recursive: true})
    return
  }
  if (!plain(stage + '/node_modules') || !plain(stage + '/' + runtime) ||
      !plain(stage + '/' + lockFile) || json(stage + '/' + runtime + '/package.json').version !== target ||
      json(stage + '/' + lockFile).packages[runtime].version !== target) return
  const moves = []
  const move = (from, to) => {
    fs.renameSync(from, to)
    moves.push([to, from])
  }
  try {
    for (const key of ready.additions) {
      if (!validAddition(key) || fs.existsSync(key)) throw Error('Package conflict')
      if (!fs.existsSync(stage + '/' + key)) continue
      const parent = path.dirname(key)
      if (!fs.existsSync(parent)) fs.mkdirSync(parent)
      if (!plain(parent) || !plain(stage + '/' + parent) || !plain(stage + '/' + key)) throw Error('Linked package')
      move(stage + '/' + key, key)
    }
    if (fingerprint() !== before || !plain(runtime)) throw Error('Project changed')
    move(runtime, stage + '/previous')
    move(stage + '/' + runtime, runtime)
    // npm may otherwise reuse its old hidden dependency tree after directory renames.
    const cache = 'node_modules/.package-lock.json'
    if (plain(cache) && fs.statSync(cache).isFile()) fs.unlinkSync(cache)
    fs.renameSync(stage + '/' + lockFile, lockFile)
  } catch (error) {
    for (const [from, to] of moves.reverse()) fs.renameSync(from, to)
    throw error
  }
  fs.rmSync(stage, {recursive: true})
}

/** Recover an interrupted pair of renames before inspecting the installed version. */
function recover() {
  const previous = stage + '/previous'
  if (!plain(stage) || !plain(previous) || !plain(stage + '/ready.json')) return
  const ready = json(stage + '/ready.json')
  if (ready.target !== target) return
  if (!fs.existsSync(runtime)) fs.renameSync(previous, runtime)
  else if (plain(runtime) && json(runtime + '/package.json').version === target) {
    if (json(lockFile).packages[runtime]?.version === target) {
      fs.rmSync(stage, {recursive: true})
    } else if (ready.before === fingerprint() && plain(stage + '/node_modules')) {
      fs.renameSync(runtime, stage + '/' + runtime)
      fs.renameSync(previous, runtime)
    }
  }
}

/** Leave local, linked, pinned and non-npm projects entirely under developer control. */
function main() {
  if (!/^\d+\.\d+\.\d+$/.test(target) || !plain('node_modules')) return
  if (mode === 'apply') recover()
  if (!['package.json', lockFile, 'node_modules', runtime, runtime + '/package.json'].every(plain) ||
      ['yarn.lock', 'pnpm-lock.yaml', 'npm-shrinkwrap.json', 'bun.lock', 'bun.lockb'].some(file => fs.existsSync(file))) return
  const before = fingerprint()
  const pkg = json('package.json')
  const spec = pkg.dependencies?.[name]
  const current = json(runtime + '/package.json')
  if (pkg.workspaces || pkg.packageManager && !pkg.packageManager.startsWith('npm@') ||
      current.name !== name || !eligible(spec, current.version)) return
  const lock = json(lockFile)
  if (lock.lockfileVersion !== 3 || lock.packages['']?.dependencies?.[name] !== spec ||
      lock.packages[runtime]?.version !== current.version || lock.packages[runtime].link ||
      !/^https:\/\//.test(lock.packages[runtime].resolved)) return
  if (mode === 'apply') return apply(before)
  if (mode !== 'prepare' || fs.existsSync(stage) || !isDeepStrictEqual(pkg.dependencies, lock.packages[''].dependencies)) return
  if (Object.values(lock.packages).some(entry => entry.link || entry.resolved && !/^https:\/\//.test(entry.resolved))) return
  prepare(lock, before)
}

main()
