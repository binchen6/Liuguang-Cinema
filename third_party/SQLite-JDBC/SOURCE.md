# SQLite JDBC

Pinned official release: [xerial/sqlite-jdbc 3.54.1.0](https://github.com/xerial/sqlite-jdbc/releases/tag/3.54.1.0), SQLite 3.54.1.

The Maven build includes only the Java driver and Windows native classifier. Both downloaded files were checked against their official GitHub release asset SHA-256 digests:

| Classifier | SHA-256 |
| --- | --- |
| `without-natives` | `40b49da8194ea8ca9329f8cd3aaa50a10eff926366443a5a0077004f2c528da1` |
| `natives-windows` | `36141a613eb82eb776e82fc51f8257c2d046541d918cfb745becafd05778bc55` |

The original Apache and BSD notices are retained beside this file and included in the installer licenses directory. The SQLite core is in the public domain. No upstream source changes are applied. Android-facing SQL contracts are implemented in `engine/catvod/src/main/java/android/database` using the actual JDBC connection.

`scripts/java/tv/engine/SQLiteHostRegression.java` verifies native version, file format, parameter binding, transactions, concurrency, cursor refresh, reference lifetimes and persistence across separate JVMs on Windows.
